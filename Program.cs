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

    static void Main(string[] args)
    {
        var level = Level.Parse(File.ReadAllText(args[0]));

        // optional second argument: a .sol file => only verify it, don't run the solver
        if (args.Length > 1 && Path.GetExtension(args[1]).Equals(".sol", StringComparison.OrdinalIgnoreCase))
        {
            var solution = string.Concat(File.ReadAllText(args[1]).Where(c => !char.IsWhiteSpace(c)));
            var error = SolutionVerifier.Verify(level, solution);
            Console.WriteLine(error == null ? "OK" : $"WRONG: {error}");
            Environment.ExitCode = error == null ? 0 : 1;
            return;
        }

        solver = new Solver(level);

        unsafe
        {
            Console.WriteLine($"move: {sizeof(Move)}, hashstate: {sizeof(HashState)}, ptr: {sizeof(IntPtr)}, ToProc: {sizeof(ToProcess)}|{sizeof(ToProcessBck)} threads: 2x{Solver.NumSolverThreadsPerSide}");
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


        watch = new Stopwatch();
        watch.Start();

        try
        {
            Task.WhenAny([
                solver.Solve().ContinueWith((_) => { finished = true; }),
                PrintStats()
            ]).Wait();
        }
        catch (AggregateException ae)
        {
            foreach (var e in ae.InnerExceptions)
            {
                Console.WriteLine(e.Message);
            }
        }

        watch.Stop();
        PrintCurrentStats();
        Console.WriteLine();
        Console.WriteLine("Time: " + watch.Elapsed);

        Prof.Report();
        solver.PrintSolution();
    }

    private static async Task PrintStats()
    {
        PerformanceCounter.Register("fwd_working_set", () => solver.statesToProcess.Count);
        PerformanceCounter.Register("bck_working_set", () => solver.statesToProcessBck.Count);
        PerformanceCounter.Register("fwd_visited_set", () => solver.forwardVisitedStates.Count);
        PerformanceCounter.Register("bck_visited_set", () => solver.backwardVisitedStates.Count);


        while (!finished)
        {
            await Task.Delay(500);
            PrintCurrentStats();

            if (Process.GetCurrentProcess().WorkingSet64 > (8L << 30))
            {    // 8GB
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
            $" Active: {Num(solver.statesToProcess.Count)}|{Num(solver.statesToProcessBck.Count)}",
            $" ({Num(fwdActiveRate)}|{Num(bckActiveRate)}/s)",
            $" - Visited: {Num(solver.forwardVisitedStates.Count)}|{Num(solver.backwardVisitedStates.Count)}",
            $" ({Num(fwdVisitedRate)}|{Num(bckVisitedRate)}/s)",
            // $" LP: {solver.statesToProcess.lpd_counter}|{solver.statesToProcessBck.lpd_counter}",
            // $" AvgProbe: {Num((double)solver.forwardVisitedStates._probe_count / solver.forwardVisitedStates._findKeyOrEmpty_count)}|{Num((double)solver.backwardVisitedStates._probe_count / solver.backwardVisitedStates._findKeyOrEmpty_count)}",
            $" MaxPrio: {solver.statesToProcess.buckets.Count}|{solver.statesToProcessBck.buckets.Count}",
            "                "
        ));

        // solver.forwardVisitedStates._probe_count = 0;
        // solver.forwardVisitedStates._findKeyOrEmpty_count = 0;
        // solver.backwardVisitedStates._probe_count = 0;
        // solver.backwardVisitedStates._findKeyOrEmpty_count = 0;
    }
}

