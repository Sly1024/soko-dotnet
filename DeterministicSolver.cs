using System;
using System.Linq;
using System.Threading.Tasks;

namespace soko;

/// <summary>
/// Single-threaded, deterministic version of the solver (--deterministic): one forward and one backward solver, alternating
/// one expansion each, in a single task. The same level always gives the same search, so the number of expanded states is
/// an exact, reproducible metric for comparing changes to the search (one run instead of many noisy ones).
///
/// Everything else is already deterministic: the Zobrist bitstrings use a fixed seed, the order of a bucket only depends
/// on the order of its pushes and pops, a state loaded from the queue always has its boxes sorted by cell, the PI-corral
/// detection scans the cells in order. The nondeterminism of the normal solver comes only from the threads (dequeue
/// order, which thread's TryAdd wins and so which move is stored, a temporarily stale lowestPriority, when the frontiers
/// meet).
/// With a single thread the concurrent collections behave like plain ones and lowestPriority is always exact, so the
/// background thread that corrects it isn't started.
///
/// It's ~6-10x slower in wall time than the normal solver (1 core instead of 12).
/// </summary>
public class DeterministicSolver<TEntry>(Level level, StateCodec codec) : Solver<TEntry>(level, codec) where TEntry : struct
{
    protected override int ForwardThreadCount => 1;
    protected override int BackwardThreadCount => 1;
    protected override bool UseLowestPriorityDetector => false;
    protected override int PausingLoops => 1;

    public long ForwardExpansions { get; private set; }
    public long BackwardExpansions { get; private set; }
    public override (long forward, long backward)? DeterministicExpansions => (ForwardExpansions, BackwardExpansions);
    private string details;
    public override string DeterministicDetails => details;

    protected override Task Run(ForwardSolverThread[] fwdSolvers, BackwardSolverThread[] bckSolvers)
    {
        var fwd = fwdSolvers.Single();
        var bck = bckSolvers.Single();
        return Task.Run(() =>
        {
            try
            {
                while (!Finished)
                {
                    if (pauseRequested) { PauseHere(() => { fwd.FlushHeld(); bck.FlushHeld(); }); continue; }   // memory wipe
                    fwd.SolveForwardOneStep();
                    if (Finished) break;
                    bck.SolveReverseOneStep();
                }
            }
            finally
            {
                ForwardExpansions = fwd.Expansions;
                BackwardExpansions = bck.Expansions;
                details = $"heuristic {fwd.HeuristicCalls + bck.HeuristicCalls:N0}, parents put back {fwd.Requeues + bck.Requeues:N0}, " +
                    $"queue at the end {ForwardQueueCount:N0} + {BackwardQueueCount:N0}";
            }
        });
    }
}
