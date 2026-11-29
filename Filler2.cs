using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace soko;

/// <summary>
/// 4-way flood fill with an explicit stack, used for the player-reachable area.
///
/// The stack is a plain int[] with the stack pointer in a local variable (a register), instead of a DynamicList:
/// DynamicList's Add/Pop read and write its fields (items, idx) through memory every time, Add checks the capacity,
/// and every array access is bounds-checked. Here none of that is needed:
/// - each cell is pushed at most once (it's marked before the push), so a stack as large as the table never overflows
/// - the level has a wall perimeter, so the fill never steps outside the table: no bounds checks (ref + Unsafe.Add)
/// Measured on real boards (fill benchmark, Phase 8): 1.6-2.4x faster than the DynamicList version.
/// </summary>
public class Filler2
{
    private int[] stack = [];

    /// <summary>
    /// Fills the cells reachable from startPos with `reachable` (cells with a value &lt; reachable are fillable,
    /// WALL/BOX are larger than any watermark).
    /// </summary>
    /// <returns>the minimum index of the filled area (normalized player position)</returns>
    public int Fill(int[] table, int width, int startPos, int reachable)
    {
        if (stack.Length < table.Length) stack = new int[table.Length];

        ref int t = ref MemoryMarshal.GetArrayDataReference(table);
        ref int st = ref MemoryMarshal.GetArrayDataReference(stack);
        int sp = 0;
        int min = startPos;

        Unsafe.Add(ref t, startPos) = reachable;
        Unsafe.Add(ref st, sp++) = startPos;

        while (sp > 0)
        {
            int pos = Unsafe.Add(ref st, --sp);
            Prof.Inc(Prof.C.ReachFillCells);
            if (pos < min) min = pos;

            int p;
            p = pos + 1;     if (Unsafe.Add(ref t, p) < reachable) { Unsafe.Add(ref t, p) = reachable; Unsafe.Add(ref st, sp++) = p; }
            p = pos - 1;     if (Unsafe.Add(ref t, p) < reachable) { Unsafe.Add(ref t, p) = reachable; Unsafe.Add(ref st, sp++) = p; }
            p = pos + width; if (Unsafe.Add(ref t, p) < reachable) { Unsafe.Add(ref t, p) = reachable; Unsafe.Add(ref st, sp++) = p; }
            p = pos - width; if (Unsafe.Add(ref t, p) < reachable) { Unsafe.Add(ref t, p) = reachable; Unsafe.Add(ref st, sp++) = p; }
        }
        return min;
    }
}
