
using System;
using System.Runtime.CompilerServices;
using System.Text;

namespace soko;

public class PlayerReachable
{
    public const int WALL = int.MaxValue;
    public const int BOX = WALL - 1;
    public const int BLOCKED = BOX;
    public const int MAX_REACHABLE = BLOCKED;

    readonly int width;

    public readonly int[] table;
    int currentReachable;
    bool valid = false;
    public bool isValid => valid;

    public int playerPosition;

    readonly MarkedList markedPositions;

    Filler2 filler = new Filler2();
    Level level;

    public PlayerReachable(Level level, int[] boxPositions, int playerPos) {
        this.level = level;
        width = level.width;
        playerPosition = playerPos;

        table = new int[level.table.Length];
        currentReachable = 1;
        FillTable(level, boxPositions);

        markedPositions = new MarkedList(table.Length, boxPositions.Length);
    }

    public void CopyFrom(PlayerReachable other) {
        playerPosition = other.playerPosition;
        Array.Copy(other.table, table, table.Length);
        currentReachable = other.currentReachable;
        valid = other.valid;
    }

    private void FillTable(Level level, int[] boxPositions) {
        for (var i = 0; i < table.Length; i++) {
            table[i] = level.table[i].has(Cell.Wall) ? WALL : 0;
        }
        foreach (var box in boxPositions) {
            table[box] = BOX;
        }
    }

    public void ClearTable() {
        for (var i = 0; i < table.Length; i++) {
            if (table[i] < BLOCKED) table[i] = 0;
        }
    }

    public void CalculateReachableMap()
    {
        Prof.Inc(Prof.C.ReachCalcCalls);
        if (valid) return;
        Prof.Inc(Prof.C.ReachFills);

        // if currentReachable overflows
        if (++currentReachable >= MAX_REACHABLE)
        {
            ClearTable();
            currentReachable = 1;
        }

        playerPosition = filler.Fill(table, width, playerPosition, currentReachable);

        valid = true;
    }

    /// <summary>
    /// Numbers the rooms (the free cells the player can't reach, one number per connected area) in `rooms`, a copy of
    /// this table: WALL / BOX stay, the player's cells hold `playerValue`, the cells of room r hold playerValue + 1 + r.
    /// This table stays valid (numbering the rooms in place would leave the player's area with an old number, and the
    /// next reachable check would have to fill it again).
    /// </summary>
    /// <returns>the number of rooms</returns>
    public int CalculateRooms(int[] rooms, out int playerValue)
    {
        // the room numbers must stay below BLOCKED: if they wouldn't, start the numbering over (rare)
        if (currentReachable + table.Length >= MAX_REACHABLE)
        {
            ClearTable();
            currentReachable = 0;
            valid = false;
        }
        CalculateReachableMap();

        Array.Copy(table, rooms, table.Length);
        playerValue = currentReachable;
        int next = playerValue;

        // minor optimization, start in the second row, first one is full WALL, also stop before the last row
        for (var i = width; i < rooms.Length - width; i++)
        {
            // free and not reachable: stale numbers of earlier fills are all below the player's (WALL / BOX are above,
            // the rooms filled so far too)
            if (rooms[i] < playerValue)
            {
                filler.Fill(rooms, width, i, ++next);
            }
        }

        return next - playerValue;
    }

    public bool this[int idx] => table[idx] == currentReachable;

    public bool Blocked(int idx) => table[idx] >= BLOCKED;

    public void Invalidate() => valid = false;

    /*
     * Incremental update of the reachable table after a box move from A (boxPos) to B (newBoxPos).
     * The same logic works for pushes and pulls, forwards and backwards.
     *
     * Closing (B becomes a box): this can split the player's area. It is safe (no split) if
     *   - B was not reachable (it was in another room, nothing changes for the player's area), or
     *   - B is a "leaf": besides A it has at most one free neighbour. Before the move A was a box, so B was entered
     *     through that single neighbour, which is therefore connected to the player without going through B, or
     *   - the ring test: all free neighbours of B are connected through the 8 cells around B.
     * Otherwise we give up and do a full re-fill later (valid = false).
     *
     * Opening (A becomes free): if A is reachable (always for a push - the player stands there), its other neighbours
     * may belong to a room that was closed before. Flood-filling from A with the current watermark only visits the
     * cells that are not reachable yet, so it costs exactly the size of the newly opened room(s).
     *
     * playerPosition is the normalized (minimum index) position of the player's area, we keep that up-to-date as well.
     */

    // ring around a cell, clockwise from N; 4-neighbours are the even bits (N, E, S, W)
    private int[] RingOffsets => ringOffsets ??= [-width, -width + 1, 1, width + 1, width, width - 1, -1, -width - 1];
    private int[] ringOffsets;

    // [8-bit free-pattern of the ring] = true if all free 4-neighbours are in ONE run of consecutive free ring cells
    private static readonly bool[] ringConnected = BuildRingTable();

    private static bool[] BuildRingTable()
    {
        var result = new bool[256];
        for (int p = 0; p < 256; p++)
        {
            if (p == 255) { result[p] = true; continue; }
            // start right after a blocked cell so circular runs aren't split in two
            int start = 0;
            while (((p >> start) & 1) == 1) start++;
            int runs = 0;
            bool inRun = false, ok = true;
            int runWithNeighbour = -1;
            for (int k = 1; k <= 8; k++)
            {
                int i = (start + k) % 8;
                bool free = ((p >> i) & 1) == 1;
                if (free && !inRun) runs++;
                inRun = free;
                if (free && i % 2 == 0)
                {
                    if (runWithNeighbour == -1) runWithNeighbour = runs;
                    else if (runWithNeighbour != runs) ok = false;
                }
            }
            result[p] = ok;
        }
        return result;
    }

    /// <summary>Placing a box on b keeps b's free neighbours connected through the 8 surrounding cells (a is free).</summary>
    private bool RingConnected(int b)
    {
        var offs = RingOffsets;
        int bits = 0;
        for (int i = 0; i < 8; i++)
        {
            if (table[b + offs[i]] < BLOCKED) bits |= 1 << i;
        }
        return ringConnected[bits];
    }

    /// <summary>b has at most one free neighbour other than a</summary>
    private bool IsLeaf(int b, int a)
    {
        int free = 0;
        if (b - 1 != a && table[b - 1] < BLOCKED) free++;
        if (b + 1 != a && table[b + 1] < BLOCKED) free++;
        if (b - width != a && table[b - width] < BLOCKED) free++;
        if (b + width != a && table[b + width] < BLOCKED) free++;
        return free <= 1;
    }

    /// <summary>
    /// Call after the table cells of A and B are updated (B = BOX, A = currentReachable if reachable).
    /// </summary>
    /// <returns>true if the table is still valid</returns>
    private bool UpdateIncrementally(int a, int b, bool bWasReachable, bool aReachable)
    {
        if (!valid) return false;

        // closing
        if (bWasReachable && !IsLeaf(b, a) && !RingConnected(b)) return false;

        // opening
        if (aReachable)
        {
            int minPos = a;
            // a neighbour that is free, but not reachable => a closed room opens up (BOX/WALL are > currentReachable)
            if (table[a - 1] < currentReachable || table[a + 1] < currentReachable ||
                table[a - width] < currentReachable || table[a + width] < currentReachable)
            {
                minPos = filler.Fill(table, width, a, currentReachable);
                Prof.Inc(Prof.C.ReachIncrementalFill);
            }
            if (minPos < playerPosition) playerPosition = minPos;
        }

        // the minimum cell got covered by the box, find the next one (there must be one: the player's cell)
        if (playerPosition == b)
        {
            while (table[++playerPosition] != currentReachable) ;
        }

        return true;
    }

    public void ApplyPushMove(int boxPos, int newBoxPos, int offset) {
        bool bWasReachable = table[newBoxPos] == currentReachable;
        Prof.Inc(valid ? Prof.C.ReachWalkMoveValid : Prof.C.ReachWalkMoveInvalid);

        table[newBoxPos] = BOX;
        table[boxPos] = currentReachable;

        if (UpdateIncrementally(boxPos, newBoxPos, bWasReachable, aReachable: true)) {
            Prof.Inc(Prof.C.ReachWalkMoveKept);
        } else {
            valid = false;
            playerPosition = boxPos;
        }
    }

    /// <summary>
    /// Reverts the step if failed (deadlock)
    /// </summary>
    /// <returns>true if deadlocked</returns>
    public bool ApplyPushMoveAndCheckDeadlock(int boxPos, int newBoxPos)
    {
        var oldReachable = table[newBoxPos];

        table[newBoxPos] = BOX;
        table[boxPos] = currentReachable;

        _pullmoveCnt++;

        if (isBoxPushDeadLocked(newBoxPos))
        {
            _pulldeadlockCnt++;
            table[newBoxPos] = oldReachable;
            table[boxPos] = BOX;
            return true;
        }

        Prof.Inc(valid ? Prof.C.ReachChildMoveValid : Prof.C.ReachChildMoveInvalid);
        if (UpdateIncrementally(boxPos, newBoxPos, oldReachable == currentReachable, aReachable: true))
        {
            Prof.Inc(Prof.C.ReachChildMoveKept);
        }
        else
        {
            valid = false;
            playerPosition = boxPos;
        }

        return false;
    }

    // A pull's box position (A) is reachable if any of its neighbours (except B, the new box position) is reachable
    private int PullBoxPosReachable(int boxPos, int offset)
    {
        var ortho = (level.width + 1) - Math.Abs(offset);
        return (table[boxPos + offset] == currentReachable || table[boxPos + ortho] == currentReachable || table[boxPos - ortho] == currentReachable) ? currentReachable : 0;
    }

    public void ApplyPullMove(int boxPos, int newBoxPos, int offset) {
        var boxPosReachable = PullBoxPosReachable(boxPos, offset);
        Prof.Inc(valid ? Prof.C.ReachWalkMoveValid : Prof.C.ReachWalkMoveInvalid);

        table[newBoxPos] = BOX;
        table[boxPos] = boxPosReachable;

        // B (newBoxPos) is where the player stood => it was reachable
        if (UpdateIncrementally(boxPos, newBoxPos, bWasReachable: true, boxPosReachable == currentReachable)) {
            Prof.Inc(Prof.C.ReachWalkMoveKept);
        } else {
            valid = false;
            playerPosition = newBoxPos - offset;
        }
    }

    public int _pullmoveCnt = 0;
    public int _pulldeadlockCnt = 0;

    public bool ApplyPullMoveAndCheckDeadlock(int boxPos, int newBoxPos, int offset) {
        var oldReachable = table[newBoxPos];

        var boxPosReachable = PullBoxPosReachable(boxPos, offset);
        table[newBoxPos] = BOX;
        table[boxPos] = boxPosReachable;

        _pullmoveCnt++;

        if (isBoxPullDeadLocked(newBoxPos)) {
            _pulldeadlockCnt++;
            table[newBoxPos] = oldReachable;
            table[boxPos] = BOX;
            return true;
        }

        Prof.Inc(valid ? Prof.C.ReachChildMoveValid : Prof.C.ReachChildMoveInvalid);
        if (UpdateIncrementally(boxPos, newBoxPos, bWasReachable: true, boxPosReachable == currentReachable)) {
            Prof.Inc(Prof.C.ReachChildMoveKept);
        } else {
            valid = false;
            playerPosition = newBoxPos - offset;
        }

        return false;
    }


    // for debugging
    internal void PrintTable()
    {
        var sb = new StringBuilder("\n");
        for (var i = 0; i < table.Length; i++) {
            sb.Append(i == playerPosition ? '@' : table[i] switch {
                WALL => "#",
                BOX => "$",
                _ => this[i] ? "." : " "
            });
            sb.Append(" ");
            if (i % width == width - 1) sb.Append("\n");
        }
        Console.WriteLine(sb.ToString());
        Console.WriteLine($"PlayerPos: {playerPosition}");
    }

    public bool isBoxPushDeadLocked(int boxPos)
    {
        markedPositions.ResetMarked();
        Prof.Inc(Prof.C.FreezeChecks);

        if (isBoxPushable(boxPos)) return false;
        Prof.Inc(Prof.C.FreezeDeadlocks);   // (or all frozen boxes on goals, see below)

        // we have a list of non-movable boxes, need to check if they're all on goal positions
        var blockedBoxes = markedPositions.list;
        for (int i = markedPositions.count - 1; i >= 0; --i) {
            if (!level.table[blockedBoxes[i]].has(Cell.Goal)) return true;
        }

        // all frozen boxes are on goals - but they are walls from now on, they may cut off other boxes from all free goals
        return FrozenBoxesCutOffOtherBoxes(push: true);
    }

    // "Deadlock due to frozen boxes": the frozen boxes (markedPositions) are treated as walls. A reverse search from the
    // targets that are not occupied by a frozen box finds the cells from which a box can still reach such a target (other
    // boxes are ignored). Any other box outside these cells can never reach a target: deadlock.
    // Forward search: pushes to goals. Backward search: pulls to the initial box positions.
    // Only runs when a move freezes boxes on targets, which is rare.
    private int[] liveMark;
    private int liveStamp;
    private int[] liveStack;
    private bool FrozenBoxesCutOffOtherBoxes(bool push)
    {
        liveMark ??= new int[table.Length];
        liveStack ??= new int[table.Length];
        if (++liveStamp == int.MaxValue) { Array.Clear(liveMark); liveStamp = 1; }

        int w = width;
        int sp = 0;
        foreach (var g in push ? level.goalPositions : level.boxPositions)
        {
            if (markedPositions.IsMarked(g)) continue;
            liveMark[g] = liveStamp;
            liveStack[sp++] = g;
        }
        while (sp > 0)
        {
            int y = liveStack[--sp];
            // push: a box arrives at y from x = y - d, pushed by a player at x - d
            // pull: a box arrives at y from x = y + d, pulled by a player who walks from y to y - d
            foreach (var d in (ReadOnlySpan<int>)[-1, 1, -w, w])
            {
                int x = push ? y - d : y + d, p = push ? x - d : y - d;
                if (liveMark[x] == liveStamp || table[x] == WALL || markedPositions.IsMarked(x)) continue;
                if (table[p] == WALL || markedPositions.IsMarked(p)) continue;
                liveMark[x] = liveStamp;
                liveStack[sp++] = x;
            }
        }

        for (int i = 0; i < table.Length; i++)
        {
            if (table[i] == BOX && !markedPositions.IsMarked(i) && liveMark[i] != liveStamp)
            {
                Prof.Inc(Prof.C.DeadlockFrozenCutOff);
                return true;
            }
        }
        return false;
    }

    // if this returns false, we need the participating boxes to be marked!
    private bool isBoxPushable(int boxPos)
    {
        Prof.Inc(Prof.C.FreezeSteps);
        if (markedPositions.IsMarked(boxPos)) return false;

        // An axis is blocked if there's a wall on either side, or a dead cell on BOTH sides (pushing the box either way
        // would put it on a dead cell), or a box on either side that is blocked itself (checked below).
        var cells = level.table;
        var w = width;
        bool hDead = cells[boxPos - 1].has(Cell.PushDeadCell) && cells[boxPos + 1].has(Cell.PushDeadCell);
        bool vDead = cells[boxPos - w].has(Cell.PushDeadCell) && cells[boxPos + w].has(Cell.PushDeadCell);

        // if it's free either horizontally or vertically, then it's movable
        int H1 = table[boxPos - 1];
        int H2 = table[boxPos + 1];
        if (H1 < BLOCKED && H2 < BLOCKED && !hDead) return true;

        int V1 = table[boxPos - w];
        int V2 = table[boxPos + w];
        if (V1 < BLOCKED && V2 < BLOCKED && !vDead) return true;

        // temporarily mark the box so we avoid recursive loops
        markedPositions.MarkPos(boxPos);

        // at this point we know that both directions are blocked, need to check if the neighbour boxes are movable

        // Note: The middle "&" is NOT a short-circuiting operator.
        // We need that so that isBoxMovable() is called for the other side (H2/V2) even if the left-hand is false
        // to mark the boxes "blocked" and isBoxDeadLocked() will check if they are on a goal position
        // Imagine the following case: we push the lower box up into the corner (the only goal position)
        // ####    ####
        // #.$  => #*$
        // #$      #
        // Now (... || H1 < BLOCKED) fails because there's a WALL to the left of the box in the corner, but we still need to mark the 
        // box on the right as blocked so we can check, and if it's not on a goal position, this is a deadlock!
        // (a dead-cell axis has no boxes next to the box to mark: a box on a dead cell is never in a valid state)
        if (!hDead && ((H1 == BOX ? isBoxPushable(boxPos - 1) : H1 != WALL) & (H2 == BOX ? isBoxPushable(boxPos + 1) : H2 != WALL)) ||
            !vDead && ((V1 == BOX ? isBoxPushable(boxPos - w) : V1 != WALL) & (V2 == BOX ? isBoxPushable(boxPos + w) : V2 != WALL)))
        {
            markedPositions.UnmarkPos(boxPos);
            return true;
        }

        return false;
    }

    public bool isBoxPullDeadLocked(int boxPos)
    {
        markedPositions.ResetMarked();

        if (isBoxPullable(boxPos)) return false;

        // we have a list of non-movable boxes, need to check if they're all on initial box positions
        var blockedBoxes = markedPositions.list;
        for (int i = markedPositions.count - 1; i >= 0; --i) {
            // level.table[] never changes, it stores the initial box positions
            if (!level.table[blockedBoxes[i]].has(Cell.Box)) return true;
        }

        // all frozen boxes are on initial box positions, but they may cut off other boxes from all free initial positions
        return FrozenBoxesCutOffOtherBoxes(push: false);
    }

    // if this returns false, we need the participating boxes to be marked!
    private bool isBoxPullable(int boxPos)
    {
        if (markedPositions.IsMarked(boxPos)) return false;

        // A pull in direction d puts the box on box + d: not possible if that's a (pull) dead cell, whatever the player does.
        var cells = level.table;

        // if the next 2 cells are free in either of the 4 directions (and the first one isn't dead), then it's movable
        if (table[boxPos - 1] < BLOCKED && table[boxPos - 2] < BLOCKED && !cells[boxPos - 1].has(Cell.PullDeadCell)) return true;
        if (table[boxPos + 1] < BLOCKED && table[boxPos + 2] < BLOCKED && !cells[boxPos + 1].has(Cell.PullDeadCell)) return true;

        var w = width;
        if (table[boxPos - w] < BLOCKED && table[boxPos - w - w] < BLOCKED && !cells[boxPos - w].has(Cell.PullDeadCell)) return true;
        if (table[boxPos + w] < BLOCKED && table[boxPos + w + w] < BLOCKED && !cells[boxPos + w].has(Cell.PullDeadCell)) return true;

        // temporarily mark the box so we avoid recursive loops
        markedPositions.MarkPos(boxPos);

        // at this point we know that all 4 directions are blocked, need to check if the neighbour boxes are movable

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool isPullable(int box, int dirOff)
        {
            int T1 = table[box + dirOff];
            if (T1 == WALL || cells[box + dirOff].has(Cell.PullDeadCell)) return false;

            int T2 = table[box + dirOff + dirOff];

            // T1 != BOX means it's empty, because we already checked if T1 == WALL.
            return (T1 != BOX || isBoxPullable(box + dirOff)) &   // <- NOT short-circuiting (single) "&"
                (T2 != WALL && (T2 != BOX || isBoxPullable(box + dirOff + dirOff)));
        }

        if (isPullable(boxPos, -1) || isPullable(boxPos, 1) || isPullable(boxPos, w) || isPullable(boxPos, -w))
        {
            markedPositions.UnmarkPos(boxPos);
            return true;
        }

        return false;
    }
}

