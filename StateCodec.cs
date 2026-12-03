using System;
using System.Collections.Generic;

namespace soko;

/// <summary>
/// Packs a state (box positions + normalized player position) into a few bits, for the queue entries (README Phase 19).
///
/// Boxes: the combinatorial number system. The cells a box can ever be on get indexes 0..D-1 (ascending by cell); with
/// the box indexes sorted, b1 &lt; b2 &lt; ... &lt; bn:
///     rank = C(b1, 1) + C(b2, 2) + ... + C(bn, n)
/// numbers every set of n boxes on D cells from 0 to C(D, n) - 1 without gaps, so it needs only log2(C(D, n)) bits
/// (orig_43: 39 bits instead of 88 for a bitmask). Unpacking is greedy, from the highest box down: box k is on the largest
/// x with C(x, k) &lt;= rank, then rank -= C(x, k). x only decreases, so it's one pass over the cells.
///
/// Player: the index of the normalized player position among the cells the player can ever reach.
///
/// Layout in the entry's uint words: word 0 belongs to the caller (distance), the bit stream starts at word 1:
/// [rank: RankBits][player: PlayerBits].
/// </summary>
public sealed class StateCodec
{
    private readonly int numBoxes;
    private readonly int numBoxCells;        // D
    private readonly int[] boxIndex;         // cell -> index among the box cells, -1 if a box can't be there
    private readonly int[] boxCells;         // index -> cell, ascending
    private readonly int[] playerIndex;      // cell -> index among the player cells, -1 if the player can't be there
    private readonly int[] playerCells;
    private readonly UInt128[] binom;        // [k * (D + 1) + x] = C(x, k), k = 0..n, x = 0..D

    public readonly int RankBits;
    public readonly int PlayerBits;
    public int StateBits => RankBits + PlayerBits;
    public int NumBoxes => numBoxes;

    /// <summary>Whether the player can be on this cell: reachable from the start position, ignoring the boxes.</summary>
    public bool IsPlayerCell(int cell) => playerIndex[cell] >= 0;

    public StateCodec(Level level)
    {
        int len = level.table.Length;
        numBoxes = level.boxPositions.Length;

        // box cells: any cell a box can be on in the forward (not push-dead) or the backward search (not pull-dead),
        // plus the initial box positions and the goals. Walls and the cells outside the level are dead in both.
        var isBoxCell = new bool[len];
        for (int c = 0; c < len; c++)
            if (!level.table[c].has(Cell.Wall) && (!level.pushDeadCells[c] || !level.pullDeadCells[c])) isBoxCell[c] = true;
        foreach (var c in level.boxPositions) isBoxCell[c] = true;
        foreach (var c in level.goalPositions) isBoxCell[c] = true;
        (boxIndex, boxCells) = Index(isBoxCell);
        numBoxCells = boxCells.Length;

        // player cells: everything reachable from the player's start, ignoring the boxes
        var isPlayerCell = new bool[len];
        var stack = new Stack<int>();
        isPlayerCell[level.playerPosition] = true;
        stack.Push(level.playerPosition);
        int[] off = [-1, 1, -level.width, level.width];
        while (stack.Count > 0)
        {
            int p = stack.Pop();
            foreach (var o in off)
            {
                int q = p + o;
                if (q < 0 || q >= len || isPlayerCell[q] || level.table[q].has(Cell.Wall)) continue;
                isPlayerCell[q] = true;
                stack.Push(q);
            }
        }
        (playerIndex, playerCells) = Index(isPlayerCell);

        // binomial coefficients C(x, k) for x <= D, k <= n (Pascal's triangle, checked: a level too big for 128 bits throws)
        int D = numBoxCells, n = numBoxes;
        binom = new UInt128[(n + 1) * (D + 1)];
        for (int x = 0; x <= D; x++) binom[x] = 1;                          // C(x, 0) = 1
        for (int k = 1; k <= n; k++)
            for (int x = 1; x <= D; x++)                                    // C(0, k) = 0 for k >= 1
            {
                try { binom[k * (D + 1) + x] = checked(binom[k * (D + 1) + x - 1] + binom[(k - 1) * (D + 1) + x - 1]); }
                catch (OverflowException) { throw new NotSupportedException($"Level too big for the state encoding: C({D}, {n}) doesn't fit in 128 bits"); }
            }

        RankBits = BitLength(binom[n * (D + 1) + D] - 1);
        PlayerBits = BitLength((UInt128)(playerCells.Length - 1));
    }

    private static (int[] index, int[] cells) Index(bool[] member)
    {
        var index = new int[member.Length];
        var cells = new List<int>();
        for (int c = 0; c < member.Length; c++)
        {
            index[c] = member[c] ? cells.Count : -1;
            if (member[c]) cells.Add(c);
        }
        return (index, [.. cells]);
    }

    private static int BitLength(UInt128 v) => 128 - (int)UInt128.LeadingZeroCount(v);

    /// <summary>Writes the state into words[1..] (bitwise OR: the words must be 0). The reachable map must be valid.</summary>
    public void Pack(State state, Span<uint> words)
    {
        int n = numBoxes;
        Span<int> idx = stackalloc int[n];
        var boxes = state.BoxList;
        for (int i = 0; i < n; i++)
        {
            int d = boxIndex[boxes[i]];
            if (d < 0) throw new InvalidOperationException($"Box on cell {boxes[i]}, which isn't a box cell of the state encoding");
            idx[i] = d;
        }
        idx.Sort();

        int stride = numBoxCells + 1;
        UInt128 rank = 0;
        for (int i = 0; i < n; i++) rank += binom[(i + 1) * stride + idx[i]];

        int p = playerIndex[state.reachable.playerPosition];
        if (p < 0) throw new InvalidOperationException($"Player on cell {state.reachable.playerPosition}, which isn't a player cell of the state encoding");

        int pos = 32;
        WriteBits(words, ref pos, (ulong)rank, Math.Min(RankBits, 64));
        if (RankBits > 64) WriteBits(words, ref pos, (ulong)(rank >> 64), RankBits - 64);
        WriteBits(words, ref pos, (ulong)p, PlayerBits);
    }

    /// <summary>Reads the state from words[1..]: the box cells (ascending) into `boxes`, and the player position.</summary>
    public void Unpack(ReadOnlySpan<uint> words, Span<int> boxes, out int player)
    {
        int pos = 32;
        UInt128 rank = ReadBits(words, ref pos, Math.Min(RankBits, 64));
        if (RankBits > 64) rank |= (UInt128)ReadBits(words, ref pos, RankBits - 64) << 64;
        player = playerCells[(int)ReadBits(words, ref pos, PlayerBits)];

        int stride = numBoxCells + 1;
        int x = numBoxCells - 1;
        for (int k = numBoxes; k >= 1; k--)
        {
            int row = k * stride;
            while (binom[row + x] > rank) x--;      // terminates: C(x, k) = 0 <= rank for x < k
            boxes[k - 1] = boxCells[x];
            rank -= binom[row + x];
            x--;
        }
    }

    private static void WriteBits(Span<uint> w, ref int pos, ulong v, int count)
    {
        while (count > 0)
        {
            int wi = pos >> 5, off = pos & 31;
            int take = Math.Min(32 - off, count);
            w[wi] |= (uint)(v & ((1UL << take) - 1)) << off;
            v >>= take;
            pos += take;
            count -= take;
        }
    }

    private static ulong ReadBits(ReadOnlySpan<uint> w, ref int pos, int count)
    {
        ulong v = 0;
        int got = 0;
        while (got < count)
        {
            int wi = pos >> 5, off = pos & 31;
            int take = Math.Min(32 - off, count - got);
            v |= ((w[wi] >> off) & ((1UL << take) - 1)) << got;
            got += take;
            pos += take;
        }
        return v;
    }
}
