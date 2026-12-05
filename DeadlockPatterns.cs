using System;
using System.Threading;

namespace soko;

/*
 * Deadlock patterns learned from corral deadlocks (forward search), see README Phase 23.
 *
 * A pattern is a set of box cells B and an area A (the corral, enclosed by B and walls): if every cell of B holds a box
 * and the player is outside A, none of the boxes of B can ever be pushed (each push from outside A goes onto a wall, a
 * box of B or a dead cell; the player can't get into A while B stands), and at least one of them is not on a goal: the
 * state is dead. Other boxes don't matter (they could only block more), not even boxes inside A.
 *
 * PICorralPruner finds them (a PI-corral with no legal inward push), shrinks them (removes the boxes that aren't needed,
 * e.g. boxes inside the corral that only happen to be next to the area) and adds them here. The forward search checks
 * every new child against the patterns that contain the cell its box was pushed to, before hashing / the heuristic.
 *
 * Concurrency: per cell, an immutable array of the patterns that contain the cell. Adding a pattern replaces the arrays
 * of its cells (copy + CAS, retried if another thread replaced it meanwhile); readers read the array once and never wait.
 * A reader can see a new pattern on some of its cells and not yet on others: it only misses a pruning, a pattern is
 * valid whenever it's seen. Duplicates (two threads adding the same pattern at the same time) are rare and harmless.
 * Patterns are few (a handful to a few hundred per level), so copying the arrays on insert doesn't matter.
 */
public sealed class DeadlockPattern(int[] boxes, ulong[] area)
{
    public readonly int[] boxes = boxes;     // sorted cell indices
    public readonly ulong[] area = area;     // bitmap of the cells of the corral

    public bool InArea(int cell) => (area[cell >> 6] >> (cell & 63) & 1) != 0;

    public bool SameAs(DeadlockPattern other) =>
        boxes.AsSpan().SequenceEqual(other.boxes) && area.AsSpan().SequenceEqual(other.area);
}

public sealed class DeadlockPatternStore(int cellCount)
{
    // don't let a pathological level fill the memory with patterns (never seen more than a few hundred)
    public const int MaxPatterns = 100_000;

    private readonly DeadlockPattern[][] byCell = new DeadlockPattern[cellCount][];
    private int count;

    public int Count => Volatile.Read(ref count);
    public int AreaWords { get; } = (cellCount + 63) >> 6;

    /// <returns>false if it was already there (or the store is full)</returns>
    public bool Add(DeadlockPattern pattern)
    {
        if (Count >= MaxPatterns) return false;
        var first = Volatile.Read(ref byCell[pattern.boxes[0]]);
        if (first != null)
        {
            foreach (var p in first) if (p.SameAs(pattern)) return false;
        }

        foreach (var cell in pattern.boxes)
        {
            while (true)
            {
                var old = Volatile.Read(ref byCell[cell]);
                DeadlockPattern[] updated = old == null ? [pattern] : [.. old, pattern];
                if (Interlocked.CompareExchange(ref byCell[cell], updated, old) == old) break;
            }
        }
        Interlocked.Increment(ref count);
        return true;
    }

    /// <summary>
    /// Is the child dead by a pattern? Its box was pushed to `movedTo`, the player stands where the box was
    /// (`playerCell`: if it's outside a pattern's area, the whole player area is, the area is enclosed by the pattern's
    /// boxes). `table` is the child's reachable table (boxes are PlayerReachable.BOX).
    /// </summary>
    public bool Matches(int[] table, int movedTo, int playerCell)
    {
        var list = Volatile.Read(ref byCell[movedTo]);
        if (list == null) return false;
        foreach (var p in list)
        {
            if (p.InArea(playerCell)) continue;
            bool all = true;
            foreach (var c in p.boxes)
            {
                if (table[c] != PlayerReachable.BOX) { all = false; break; }
            }
            if (all) return true;
        }
        return false;
    }
}
