using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using soko.Collections;

namespace soko;

/*
 * Memory wipe (README Phase 22), on by default. Switches:
 *   SOKO_NO_WIPE=1       off: the solver runs until it's out of memory (the 12 GB guard in Program), as before
 *   SOKO_MEM_GB=11       the memory budget (working set), default 11 GB (the hard guard in Program is 12 GB)
 *   SOKO_WIPE_KEEP=0.5   the share of each queue to keep (the better part: the lowest priorities)
 *   SOKO_WIPE_AT=x       testing: wipe every time the two visited tables hold x million states
 *
 * When memory gets tight, all solver threads pause (each puts its held child back into the queue), and:
 *   1. each queue keeps its best buckets (about SOKO_WIPE_KEEP of its states), the rest are dropped (their buffers are
 *      released);
 *   2. from every kept queue state, the path back to its root is marked in the visited table (look up the move, mark,
 *      undo the move), until a state that is already marked: these are needed to rebuild a solution;
 *   3. the unmarked states are wiped from the visited tables, in place (QuotientHashTable.SweepChunk / RepairChunk /
 *      FinishWipe), so the tables have room again without a resize;
 *   4. the solver continues.
 * The paused solver threads do steps 2-3 together with the thread that started the wipe (chunk by chunk).
 *
 * What we lose: the dropped queue states (and their subtrees, unless they are reached again another way), and the
 * duplicate detection for the wiped states (if they're reached again, they're expanded again).
 *
 * When: if the working set reaches the budget, or if a visited table wants to double (load 0.9) and the new array
 * wouldn't fit (the old and the new one are both in memory during the copy). The tables ask before every resize
 * (QuotientHashTable.CanGrow); if the answer is no, they don't grow (they run fuller for a moment, the stash takes the
 * overflow) and the watcher wipes right away. (A first version only watched the load from outside: a resize could still
 * start just before the pause, and the working set went over 12 GB during the wipe.)
 * If memory is still tight after a wipe, the next wipe comes as soon as there are a million new states (the GC needs a
 * moment to return the freed memory): continuing the search, even with less of it, is always better than stopping.
 * The hard 12 GB guard in Program only applies when the wipe is off.
 */
public partial class Solver<TEntry>
{
    // ------------------------------------------------------------------------------------------- stop the world

    protected volatile bool pauseRequested = false;
    private int pausedThreads = 0;

    private sealed class WorldJob(Action work)
    {
        public readonly Action work = work;
        public int finished = 0;
    }
    private volatile WorldJob worldJob;

    /// <summary>Overridden by the deterministic solver: the number of loops that pause (1 there).</summary>
    protected virtual int PausingLoops => ForwardThreadCount + BackwardThreadCount;

    /// <summary>Called by a solver loop when a pause is requested: runs the posted jobs until the pause ends.</summary>
    protected void PauseHere(Action flushHeld)
    {
        flushHeld();
        Interlocked.Increment(ref pausedThreads);
        WorldJob done = null;
        var spin = new SpinWait();
        while (pauseRequested)
        {
            var job = worldJob;
            if (job != null && job != done)
            {
                job.work();
                done = job;
                Interlocked.Increment(ref job.finished);
                spin.Reset();
            }
            else if (spin.NextSpinWillYield) Thread.Sleep(1);
            else spin.SpinOnce();
        }
        Interlocked.Decrement(ref pausedThreads);
    }

    /// <summary>Runs `work` on all paused solver threads and on this one, returns when all of them are done.</summary>
    private void RunOnAllThreads(Action work)
    {
        var job = new WorldJob(work);
        worldJob = job;
        work();
        while (Volatile.Read(ref job.finished) < PausingLoops) Thread.Sleep(0);
    }

    // ------------------------------------------------------------------------------------------- the watcher

    private int wipes = 0;
    public override bool MemoryWipeEnabled { get; protected set; }

    // progress of the running wipe, for the status line
    private volatile string wipePhase;
    private int wipeDone, wipeTotal;
    private long wipeStart;

    private void SetWipePhase(string phase, int total = 0)
    {
        wipeTotal = total;
        Volatile.Write(ref wipeDone, 0);
        wipePhase = phase;
    }

    public override string WipeProgress
    {
        get
        {
            var phase = wipePhase;
            if (phase == null) return null;
            int total = wipeTotal;
            string pct = total > 0 ? $" {100L * Math.Min(Volatile.Read(ref wipeDone), total) / total}%" : "";
            return $"WIPE #{wipes + 1}: {phase}{pct}, {Stopwatch.GetElapsedTime(wipeStart).TotalSeconds:F1}s";
        }
    }

    private void StartMemoryWipeWatcher()
    {
        bool enabled = Environment.GetEnvironmentVariable("SOKO_NO_WIPE") == null;
        double testAt = double.TryParse(Environment.GetEnvironmentVariable("SOKO_WIPE_AT"), out var a) ? a : 0;
        if (!enabled) return;
        MemoryWipeEnabled = true;
        double keep = double.TryParse(Environment.GetEnvironmentVariable("SOKO_WIPE_KEEP"), out var k) ? k : 0.5;
        double budgetGB = double.TryParse(Environment.GetEnvironmentVariable("SOKO_MEM_GB"), out var g) ? g : 11;
        long budget = (long)(budgetGB * (1L << 30));
        long testAtStates = (long)(testAt * 1_000_000);
        Console.WriteLine(testAt > 0
            ? $"Memory wipe: testing, every time at {testAtStates:N0} visited states, keeping {keep:P0} of each queue"
            : $"Memory wipe: budget {budgetGB} GB, keeping {keep:P0} of each queue");

        // the tables ask before growing: a resize must fit in the budget (the old and the new array are both in memory)
        if (testAt <= 0)
        {
            forwardVisitedStates.CanGrow = backwardVisitedStates.CanGrow = bytes => Environment.WorkingSet + bytes <= budget;
        }

        Task.Factory.StartNew(() =>
        {
            long nextAllowed = 0;
            while (!Finished)
            {
                Thread.Sleep(20);
                long visited = (long)forwardVisitedStates.Count + backwardVisitedStates.Count;
                string reason = null;
                if (testAt > 0)
                {
                    if (visited >= testAtStates && visited >= nextAllowed) reason = "test";
                }
                else if (forwardVisitedStates.GrowthDenied || backwardVisitedStates.GrowthDenied)
                {
                    reason = $"a visited table can't double ({(forwardVisitedStates.GrowthDenied ? "forward" : "backward")}), working set {GB(Environment.WorkingSet)}";
                }
                else if (visited >= nextAllowed)
                {
                    long ws = Environment.WorkingSet;
                    if (ws >= budget) reason = $"working set {GB(ws)}";
                }
                if (reason == null) continue;

                if (!Wipe(reason, keep)) return;
                long after = (long)forwardVisitedStates.Count + backwardVisitedStates.Count;
                // testing: wait for some new states. Otherwise only a short gap (the GC needs a moment to return the
                // freed memory): if memory is still tight, wiping again (dropping more of the queues) is always better
                // than stopping.
                nextAllowed = testAt > 0 ? after + testAtStates / 4 : after + 1_000_000;
            }
        }, TaskCreationOptions.LongRunning);
    }

    // ------------------------------------------------------------------------------------------- the wipe

    /// <returns>false if the solver finished meanwhile</returns>
    private bool Wipe(string reason, double keep)
    {
        var sw = Stopwatch.StartNew();
        wipeStart = Stopwatch.GetTimestamp();
        SetWipePhase("pausing");
        pauseRequested = true;
        while (Volatile.Read(ref pausedThreads) < PausingLoops)
        {
            if (Finished) { pauseRequested = false; wipePhase = null; return false; }
            Thread.Sleep(0);
        }
        long pauseMs = sw.ElapsedMilliseconds;
        long ws0 = Environment.WorkingSet;

        var fv = forwardVisitedStates;
        var bv = backwardVisitedStates;
        long fv0 = fv.Count, bv0 = bv.Count, fq0 = statesToProcess.Count, bq0 = statesToProcessBck.Count;

        // 1. drop the worst buckets
        SetWipePhase("drop");
        int fCut = KeptPriorities(statesToProcess, keep), bCut = KeptPriorities(statesToProcessBck, keep);
        long fDropped = statesToProcess.DropAbove(fCut), bDropped = statesToProcessBck.DropAbove(bCut);

        // 2. mark the kept queue states and their paths back to the roots
        var items = new List<(bool fwd, int bucket, int start, int end)>();
        AddMarkItems(items, true, statesToProcess, fCut);
        AddMarkItems(items, false, statesToProcessBck, bCut);
        fv.TryMark(startStateZ);
        foreach (var z in endStateZs) bv.TryMark(z);
        int nextItem = 0;
        long marked = 0, missing = 0;
        SetWipePhase("mark", items.Count);
        RunOnAllThreads(() =>
        {
            var state = new State(level, level.boxPositions, level.playerPosition);
            var boxes = new int[codec.NumBoxes];
            long myMarked = 0, myMissing = 0;
            int it;
            while ((it = Interlocked.Increment(ref nextItem) - 1) < items.Count)
            {
                var (fwd, p, start, end) = items[it];
                var bucket = (fwd ? statesToProcess : statesToProcessBck).buckets[p];
                var visited = fwd ? fv : bv;
                for (int i = start; i < end; i++)
                {
                    var entry = bucket.GetAt(i);
                    codec.Unpack(QueueEntry<TEntry>.AsWords(ref entry), boxes, out int player);
                    state.Load(boxes, player);
                    while (true)
                    {
                        ulong z = state.GetZHash();
                        if (!visited.TryGetValue(z, out ushort encoded)) { myMissing++; break; }
                        if (!visited.TryMark(z)) break;     // already marked: the rest of the path is marked too
                        myMarked++;
                        if (encoded == 0) break;            // a root (start / end state)
                        state.ApplyMove(new Move { encoded = encoded }, pull: fwd);   // undo the move
                    }
                }
                Interlocked.Increment(ref wipeDone);
            }
            Interlocked.Add(ref marked, myMarked);
            Interlocked.Add(ref missing, myMissing);
        });
        long markMs = sw.ElapsedMilliseconds;

        // 3. wipe the unmarked states: sweep, repair, new stash
        int fChunks = fv.WipeChunks, chunks = fChunks + bv.WipeChunks;
        int nextChunk = 0;
        long fKept = 0, bKept = 0;
        SetWipePhase("sweep", chunks);
        RunOnAllThreads(() =>
        {
            long myF = 0, myB = 0;
            int c;
            while ((c = Interlocked.Increment(ref nextChunk) - 1) < chunks)
            {
                if (c < fChunks) myF += fv.SweepChunk(c);
                else myB += bv.SweepChunk(c - fChunks);
                Interlocked.Increment(ref wipeDone);
            }
            Interlocked.Add(ref fKept, myF);
            Interlocked.Add(ref bKept, myB);
        });
        int passes = 0;
        long moved, totalMoved = 0;
        do
        {
            nextChunk = 0;
            moved = 0;
            SetWipePhase($"repair pass {passes + 1}", chunks);
            RunOnAllThreads(() =>
            {
                long myMoved = 0;
                int c;
                while ((c = Interlocked.Increment(ref nextChunk) - 1) < chunks)
                {
                    myMoved += c < fChunks ? fv.RepairChunk(c) : bv.RepairChunk(c - fChunks);
                    Interlocked.Increment(ref wipeDone);
                }
                Interlocked.Add(ref moved, myMoved);
            });
            passes++;
            totalMoved += moved;
        } while (moved > 0);
        SetWipePhase("stash");
        fv.FinishWipe(fKept);
        bv.FinishWipe(bKept);
        fv.GrowthDenied = bv.GrowthDenied = false;
        long wipeMs = sw.ElapsedMilliseconds;

        // the dropped buckets' buffers (and the old stashes) are garbage now
        SetWipePhase("GC");
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        long gcMs = sw.ElapsedMilliseconds - wipeMs;

        // resume
        worldJob = null;
        pauseRequested = false;
        while (Volatile.Read(ref pausedThreads) > 0) Thread.Sleep(0);
        Interlocked.Increment(ref wipes);
        wipePhase = null;

        Console.WriteLine();
        long fq1 = statesToProcess.Count, bq1 = statesToProcessBck.Count, fv1 = fv.Count, bv1 = bv.Count;
        Console.WriteLine($"Memory wipe #{wipes} ({reason}): " +
            $"queues {Pct(fq0 + bq0, fq1 + bq1)} (fwd {Pct(fq0, fq1)}, bck {Pct(bq0, bq1)}), " +
            $"visited {Pct(fv0 + bv0, fv1 + bv1)} (fwd {Pct(fv0, fv1)}, bck {Pct(bv0, bv1)}), " +
            $"working set {GB(ws0)} -> {GB(Environment.WorkingSet)}, " +
            $"{sw.Elapsed.TotalSeconds:F1} s (mark {(markMs - pauseMs) / 1000.0:F1}, wipe {(wipeMs - markMs) / 1000.0:F1}, GC {gcMs / 1000.0:F1})" +
            (missing > 0 ? $" - {missing} kept states had no path to the root!" : ""));
        return true;
    }

    private static string GB(long bytes) => $"{bytes / (double)(1L << 30):F1} GB";
    private static string Pct(long before, long after) => before == 0 ? "-0%" : $"-{100.0 * (before - after) / before:F0}%";

    /// <summary>The highest priority to keep: the lowest buckets that hold at least `keep` of the queue.</summary>
    private static int KeptPriorities(ConcurrentBucketedPriorityQueue<TEntry> queue, double keep)
    {
        long target = (long)Math.Ceiling(queue.Count * keep), sum = 0;
        int n = queue.buckets.Count;
        for (int p = 0; p < n; p++)
        {
            sum += queue.buckets[p].Count;
            if (sum >= target) return p;
        }
        return n - 1;
    }

    private const int MarkChunk = 4096;

    private static void AddMarkItems(List<(bool, int, int, int)> items, bool fwd, ConcurrentBucketedPriorityQueue<TEntry> queue, int maxPriority)
    {
        for (int p = 0; p <= maxPriority && p < queue.buckets.Count; p++)
        {
            int n = queue.buckets[p].Count;
            for (int s = 0; s < n; s += MarkChunk) items.Add((fwd, p, s, Math.Min(s + MarkChunk, n)));
        }
    }
}
