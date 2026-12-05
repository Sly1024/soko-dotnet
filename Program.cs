using System.Threading.Tasks;
using System.IO;
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;

namespace soko;

class Program
{
    static volatile bool finished = false;
    static Stopwatch watch;
    static Solver solver;
    static bool deterministic = false;     // --deterministic: single-threaded, reproducible search (DeterministicSolver)

    static void Main(string[] args)
    {
        var level = Level.Parse(File.ReadAllText(args[0]));
        deterministic = args.Contains("--deterministic");

        // optional second argument: a .sol file => only verify it, don't run the solver
        if (args.Length > 1 && Path.GetExtension(args[1]).Equals(".sol", StringComparison.OrdinalIgnoreCase))
        {
            var solution = string.Concat(File.ReadAllText(args[1]).Where(c => !char.IsWhiteSpace(c)));
            var error = SolutionVerifier.Verify(level, solution);
            Console.WriteLine(error == null ? "OK" : $"WRONG: {error}");
            Environment.ExitCode = error == null ? 0 : 1;
            return;
        }

        Console.WriteLine("Goal room: " + (level.goalRoom?.Describe(level) ?? "none"));

        // --goal-room: only show the detected goal room, don't solve
        if (args.Contains("--goal-room"))
        {
            if (level.goalRoom != null) Console.Write(level.goalRoom.Draw(level));
            return;
        }

        Console.CancelKeyPress += (sender, e) =>
        {
            Console.WriteLine("");
            Console.Write(" {0:h\\:mm\\:ss\\.f} AVG Rates: {1:0} / {2:0}; {3:0} + {4:0} = {5:0}                     ",
                watch.Elapsed,
                PerformanceCounter.Counters["fwd_working_set"].Average,
                PerformanceCounter.Counters["bck_working_set"].Average,
                PerformanceCounter.Counters["fwd_visited_set"].Average,
                PerformanceCounter.Counters["bck_visited_set"].Average,
                PerformanceCounter.Counters["fwd_visited_set"].Average +
                PerformanceCounter.Counters["bck_visited_set"].Average
            );
        };


        // goal room packing: solve the room and the rest separately (falls back to the normal solver if it doesn't work)
        if (level.goalRoom != null && !args.Contains("--no-goal-room"))
        {
            var totalWatch = Stopwatch.StartNew();
            var solution = GoalRoomPacking.Solve(level, RunSolver);
            if (solution != null)
            {
                int pushCount = solution.Count(char.IsUpper);
                Console.WriteLine($"Goal room packing: {pushCount} pushes, {solution.Length - pushCount} moves, total time {totalWatch.Elapsed}");
                Console.WriteLine(solution);
                var error = SolutionVerifier.Verify(level, solution);
                Console.WriteLine(error == null ? "OK" : $"WRONG: {error}");
                if (error != null) Environment.ExitCode = 1;
                return;
            }
            Console.WriteLine("Goal room packing failed, falling back to the normal solver");
        }

        RunSolver(level)?.PrintSolution();
    }

    /// <summary>Runs the solver on the level with the live stats, returns it (null if it couldn't even start).</summary>
    static Solver RunSolver(Level level)
    {
        // a previous run (goal room main phase) may still hold gigabytes of hash tables: release them first, otherwise the
        // memory guard in PrintStats fires immediately
        solver = null;
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();

        try
        {
            solver = Solver.Create(level, deterministic);
        }
        catch (Exception e)     // e.g. a level too big for the state encoding
        {
            Console.WriteLine($"ERROR: {e.Message}");
            Environment.ExitCode = 1;
            return null;
        }
        finished = false;

        unsafe
        {
            Console.WriteLine($"move: {sizeof(Move)}, visited slot: {sizeof(ulong)} B, {solver.Describe}, threads: {(deterministic ? "1+1 (deterministic)" : $"2x{Solver.NumSolverThreadsPerSide}")}, buckets: {Collections.BucketConfig.Describe}");
        }

        watch = new Stopwatch();
        watch.Start();

        Task solveTask;
        try
        {
            solveTask = solver.Solve();
        }
        catch (Exception e)     // Solve() itself can throw during setup (e.g. no box-goal pairing)
        {
            Console.WriteLine($"ERROR: {e.Message}");
            Environment.ExitCode = 1;
            return null;
        }

        var errors = new List<Exception>();
        try
        {
            var statsTask = PrintStats();

            // returns when the solver finished (solution found or a solver thread failed) or the stats task failed (out of memory)
            Task.WaitAny(solveTask, statsTask);
            solver.RequestStop();   // no-op if the solver already finished, otherwise stops the solver threads
            finished = true;

            try { solveTask.Wait(); }
            catch (AggregateException ae) { errors.AddRange(ae.Flatten().InnerExceptions); }

            if (statsTask.IsFaulted) errors.AddRange(statsTask.Exception.Flatten().InnerExceptions);
        }
        catch (Exception e)
        {
            errors.Add(e);
        }

        watch.Stop();
        PrintCurrentStats();
        Console.WriteLine();
        Console.WriteLine("Time: " + watch.Elapsed);
        if (solver.DeadlockPatternStats is string patterns) Console.WriteLine($"Deadlock patterns: {patterns}");

        foreach (var e in errors)
        {
            Console.WriteLine($"ERROR: {e}");
        }
        if (errors.Count > 0) Environment.ExitCode = 1;

        if (solver.DeterministicExpansions is var (fwdExp, bckExp))
        {
            Console.WriteLine($"Deterministic: {fwdExp:N0} forward + {bckExp:N0} backward = {fwdExp + bckExp:N0} expansions, " +
                $"visited {solver.ForwardVisitedCount:N0} + {solver.BackwardVisitedCount:N0}");
            if (solver.DeterministicDetails != null) Console.WriteLine($"Deterministic: {solver.DeterministicDetails}");
        }
        Prof.Report();
        return solver;
    }

    private static async Task PrintStats()
    {
        PerformanceCounter.Register("fwd_working_set", () => solver.ForwardQueueCount);
        PerformanceCounter.Register("bck_working_set", () => solver.BackwardQueueCount);
        PerformanceCounter.Register("fwd_visited_set", () => solver.ForwardVisitedCount);
        PerformanceCounter.Register("bck_visited_set", () => solver.BackwardVisitedCount);


        while (!finished)
        {
            await Task.Delay(500);
            PrintCurrentStats();

            // 12GB; with the memory wipe on (the default), the solver keeps itself within its budget instead
            if (!solver.MemoryWipeEnabled && Process.GetCurrentProcess().WorkingSet64 > (12L << 30))
            {
                throw new OutOfMemoryException();
            }
        }
        Console.WriteLine();
    }

    private static readonly string[] ThousandMark = ["", "K", "M", "B", "T", "Q"];
    private static string Num(double n)
    {
        char sign = n < 0 ? '-' : ' ';
        n = Math.Abs(n);

        int thousands = 0;
        while (n > 1000)
        {
            n *= 0.001;
            thousands++;
        }
        var result = string.Format("{0}{1:0.0}{2}", sign, n, ThousandMark[thousands]);
        while (result.Length < 7) result = " " + result;
        return result;
    }

    private static void PrintCurrentStats()
    {
        var elapsed = watch.Elapsed.TotalSeconds;
        // Console.Write("\r {0:h\\:mm\\:ss\\.f} Mem/Accu: {1} / {2} MB, GC: {3}/{4}/{5} AStates: {6}|{7} - Visited: {8}|{9} - ARates: {10}|{11} - VRates: {12}|{13}                     ", /* BranchF: {6:0.00} */

        // Each line is a self-contained "label: value" segment - comment out any line to hide it.
        // Rates call Tick() which must run every time to keep the counters correct, so compute them up front.
        var fwdActiveRate = PerformanceCounter.Counters["fwd_working_set"].Tick(elapsed);
        var bckActiveRate = PerformanceCounter.Counters["bck_working_set"].Tick(elapsed);
        var fwdVisitedRate = PerformanceCounter.Counters["fwd_visited_set"].Tick(elapsed);
        var bckVisitedRate = PerformanceCounter.Counters["bck_visited_set"].Tick(elapsed);

        Console.Write("\r" + string.Concat(
            $" {watch.Elapsed:h\\:mm\\:ss\\.f}",
            $" Mem: {Process.GetCurrentProcess().WorkingSet64 >> 20} MB",
            // $" Accu: {GC.GetTotalAllocatedBytes() >> 20} MB",
            $" GC: {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}",
            $" Active: {Num(solver.ForwardQueueCount)}|{Num(solver.BackwardQueueCount)}",
            $" ({Num(fwdActiveRate)}|{Num(bckActiveRate)}/s)",
            $" - Visited: {Num(solver.ForwardVisitedCount)}|{Num(solver.BackwardVisitedCount)}",
            $", {solver.VisitedFill.forward,4:P0}|{solver.VisitedFill.backward,4:P0} full",
            $" ({Num(fwdVisitedRate)}|{Num(bckVisitedRate)}/s)",
            // $" LP: {solver.statesToProcess.lpd_counter}|{solver.statesToProcessBck.lpd_counter}",
            // $" AvgProbe: {Num((double)solver.forwardVisitedStates._probe_count / solver.forwardVisitedStates._findKeyOrEmpty_count)}|{Num((double)solver.backwardVisitedStates._probe_count / solver.backwardVisitedStates._findKeyOrEmpty_count)}",
            $" MaxPrio: {solver.ForwardMaxPriority}|{solver.BackwardMaxPriority}",
            solver.WipeProgress is string wipe ? $" {wipe}" : "",
            "                "
        ));

        // solver.forwardVisitedStates._probe_count = 0;
        // solver.forwardVisitedStates._findKeyOrEmpty_count = 0;
        // solver.backwardVisitedStates._probe_count = 0;
        // solver.backwardVisitedStates._findKeyOrEmpty_count = 0;
    }
}

