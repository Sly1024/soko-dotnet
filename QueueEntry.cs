using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace soko;

/*
 * Queue entries: the packed state (StateCodec) and the distance, in N uints. The size depends on the level, so the
 * solver is generic in the entry type (Solver<TEntry>), and Solver.Create picks the smallest size class that fits.
 * The JIT compiles separate code for each struct type, so the generic code is as fast as a hand-written copy per size.
 *
 *     word 0:   distance << 2 | requeued << 1 | 1   (the 1 marks a valid entry: an empty Dequeue returns default = all
 *               zeros; requeued: put back by partial expansion, see Solver.PartialExpansion)
 *     word 1..: the packed state (rank, player)
 */
[InlineArray(3)] public struct Entry12 { private uint _w; }
[InlineArray(4)] public struct Entry16 { private uint _w; }
[InlineArray(5)] public struct Entry20 { private uint _w; }
[InlineArray(6)] public struct Entry24 { private uint _w; }
[InlineArray(8)] public struct Entry32 { private uint _w; }

public static class QueueEntry<TEntry> where TEntry : struct
{
    public static readonly int Words = Unsafe.SizeOf<TEntry>() / sizeof(uint);
    public const int MaxDistance = int.MaxValue >> 2;

    public static Span<uint> AsWords(ref TEntry e) => MemoryMarshal.CreateSpan(ref Unsafe.As<TEntry, uint>(ref e), Words);

    public static TEntry Make(StateCodec codec, State state, int distance)
    {
        if ((uint)distance > MaxDistance) throw new OverflowException($"Queue entry distance out of range: {distance}");
        TEntry e = default;
        var w = AsWords(ref e);
        w[0] = ((uint)distance << 2) | 1;
        codec.Pack(state, w);
        return e;
    }

    public static bool IsValid(ref TEntry e) => (AsWords(ref e)[0] & 1) != 0;
    public static int Distance(ref TEntry e) => (int)(AsWords(ref e)[0] >> 2);
    public static bool IsRequeued(ref TEntry e) => (AsWords(ref e)[0] & 2) != 0;
    public static TEntry AsRequeued(TEntry e) { AsWords(ref e)[0] |= 2; return e; }
}
