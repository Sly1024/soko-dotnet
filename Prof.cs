using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;

namespace soko;

/// <summary>
/// Lightweight per-thread profiler. All methods are [Conditional("PROFILE")], so without the PROFILE
/// define the calls (and their argument evaluation) are removed by the compiler - zero cost.
/// Build with: dotnet build soko.csproj -c Release -p:Profile=true
///
/// Each thread writes only its own arrays (no shared cache lines), the report sums them up.
/// </summary>
public static class Prof
{
    // timed sections (exclusive time, measured with Lap())
    public enum T
    {
        Dequeue, LoadState, GenMoves, PICorral, ApplyMove, ZHash, VisitedTryAdd, OtherContains,
        Heuristic, Enqueue, RevertMove, Idle, COUNT
    }

    // event counters
    public enum C
    {
        Expansions, Children, ChildKept, ChildNotKept,
        TunnelForced, TunnelFallback, PICorralPruned, PICorralPrunedMoves, PICorralDeadlock, PICorralBackwardPruned, DeadlockFrozenCutOff, FreezeChecks, FreezeSteps, FreezeDeadlocks, PatternLearned, PatternDuplicate, PatternBoxesRemoved, PatternChecks, PatternMatched, MatchingFastPath, MatchingFull, LapjvAugmented, LapjvAugmentedRows, LinearConflict,
        HashTryAddSlotCasFail, HashLockedSpin, HashResize, HashResizeTicks, HashResizeHelped, HashStashInsert,
        QEnqReserveCasFail, QEnqCommitSpin, QDeqHeadCasFail, QResize, QSpill, QRefill, QEmptyBucketSkips,
        RwReadBackoff, RwWriteWaitSpins,
        ReachCalcCalls, ReachFills, ReachFillCells,
        ReachWalkMoveValid, ReachWalkMoveInvalid, ReachWalkMoveKept,
        ReachChildMoveValid, ReachChildMoveInvalid, ReachChildMoveKept,
        ReachIncrementalFill,
        COUNT
    }

    [ThreadStatic] private static long[] times;
    [ThreadStatic] private static long[] counts;
    private static readonly ConcurrentBag<(long[] times, long[] counts)> all = [];

    private static void EnsureInit()
    {
        if (times != null) return;
        times = new long[(int)T.COUNT + 16];    // +16 padding: keep other threads' arrays off our cache lines
        counts = new long[(int)C.COUNT + 16];
        all.Add((times, counts));
    }

    [Conditional("PROFILE")]
    public static void Start(ref long t0) => t0 = Stopwatch.GetTimestamp();

    /// <summary>adds the time since t0 to section, and restarts t0 (so consecutive laps chain)</summary>
    [Conditional("PROFILE")]
    public static void Lap(T section, ref long t0)
    {
        EnsureInit();
        var now = Stopwatch.GetTimestamp();
        times[(int)section] += now - t0;
        t0 = now;
    }

    [Conditional("PROFILE")]
    public static void Inc(C counter, long by = 1)
    {
        EnsureInit();
        counts[(int)counter] += by;
    }

    [Conditional("PROFILE")]
    public static void Report()
    {
        var snapshot = all.ToArray();
        var t = new long[(int)T.COUNT];
        var c = new long[(int)C.COUNT];
        foreach (var (times, counts) in snapshot)
        {
            for (int i = 0; i < t.Length; i++) t[i] += times[i];
            for (int i = 0; i < c.Length; i++) c[i] += counts[i];
        }

        double total = t.Sum();
        Console.WriteLine();
        Console.WriteLine($"=== PROFILE ({snapshot.Length} threads, summed thread-time) ===");
        foreach (var s in Enum.GetValues<T>().Where(s => s != T.COUNT).OrderByDescending(s => t[(int)s]))
        {
            var sec = (double)t[(int)s] / Stopwatch.Frequency;
            Console.WriteLine($"  {s,-16} {sec,9:0.0} s  {100 * t[(int)s] / total,5:0.0}%");
        }
        var exp = Math.Max(1, c[(int)C.Expansions]);
        Console.WriteLine($"  per expansion: {total / Stopwatch.Frequency * 1e9 / exp:0} ns thread-time");
        Console.WriteLine("  counters:");
        foreach (var s in Enum.GetValues<C>().Where(s => s != C.COUNT))
        {
            var v = c[(int)s];
            var extra = s == C.HashResizeTicks ? $" ({(double)v / Stopwatch.Frequency:0.00} s)" : $" ({(double)v / exp:0.000}/expansion)";
            Console.WriteLine($"    {s,-22} {v,14:N0}{extra}");
        }
    }
}
