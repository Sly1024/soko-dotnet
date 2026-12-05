using System.Text;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Linq;
using System.Threading;
using soko.Collections;

namespace soko;

// visited states: Zobrist hash -> the move that led to the state (no parent hash, see README Phase 19)
using StateTable = QuotientHashTable;

public class SolutionIndicator
{
    public ulong commonState = 0;
    public uint[] commonPacked;     // the meeting state, packed (written by the thread whose CAS on commonState won)
}

/// <summary>
/// The non-generic part of the solver: the settings, the factory, and what the rest of the program needs (statistics,
/// the solution). The search itself is in Solver&lt;TEntry&gt;, generic in the queue entry type: its size depends on the
/// level (the packed state, see StateCodec / QueueEntry).
/// </summary>
public abstract class Solver
{
    public static readonly int NumSolverThreadsPerSide = 4;  //(Environment.ProcessorCount-2) / 2;

    // add this number to the already made steps if the box we're moving is not the same as the previous step
    // in order to guide the A* to pick states that move the same box
    public static readonly int PunishNotSameBox = 2;

    // The best child of an expansion is expanded next by the same thread (skipping the queue) if its priority is
    // <= the lowest priority in the queue + HoldSlack. 0 keeps the A* order. Larger values make the search greedier:
    // on orig_43, 2-3 gave ~8% more states/s, but the effect on the number of visited states was lost in the noise.
    public static readonly int HoldSlack = 0;

    // priority = HeuristicWeight * h + g. With the minimum matching heuristic, 1 is best for orig_43 (1s vs 3s), 3-4 for
    // orig_2/orig_3/orig_17, but 3 is worse for orig_4 (out of memory vs. solved in 2:13). 2 is the best compromise.
    public static readonly int HeuristicWeight = 2;

    /*
     * Tunnels: if the last move put a box on a tunnel cell (walls on both sides, perpendicular to the movement), and the
     * next cell in the same direction is a tunnel cell too, the only move worth considering is moving the same box
     * further. Any position inside the tunnel is equivalent for the rest of the board (the box blocks the tunnel the same
     * way), so we lose nothing, and it cuts all the other branches of this state. We stop at the last tunnel cell, and
     * on a goal (forward) / initial box position (backward), because the box might need to stay there.
     * If the continuation is not a possible move (e.g. dead cell ahead), the state is expanded normally.
     */
    // orig_3: ~30% fewer visited states.
    public static readonly bool TunnelMacros = true;

    // PI-corral pruning in the forward search (see PICorral.cs). orig_43: ~7M instead of ~110M visited states (3s vs 55s).
    public static readonly bool PICorralPruning = true;
    // Deadlock patterns learned from dead PI-corrals, checked for every new child (DeadlockPatterns.cs). SOKO_NO_PATTERNS=1: off.
    public static readonly bool DeadlockPatterns = Environment.GetEnvironmentVariable("SOKO_NO_PATTERNS") == null;
    // The backward search could drop predecessors from which the forward search (with PI-corral pruning) wouldn't push
    // the box: valid, but those are exactly the states the forward search visits all the time, so the two searches meet
    // later. orig_4: not solved in 400s (forward search 233M states) instead of 43s. Off.
    public static readonly bool PICorralPruningBackward = false;

    /*
     * Partial expansion (PEA*, experiment, switch: SOKO_PEA=1). A state popped at priority P only adds the children with
     * priority <= P to the visited table and the queue. The others are not stored at all; instead the parent goes back
     * into the queue at the lowest priority among them, and when it's popped from there it generates its children again
     * (the ones already added are duplicates now, the next priority level gets added). Children the search never gets
     * to are never stored, at the cost of generating children (and computing their heuristic) again.
     * A child that is in the other side's visited table is added right away (that's the meeting state), a dead child
     * (heuristic: unreachable) is added to the visited table so it isn't evaluated again.
     */
    public static readonly bool PartialExpansion = Environment.GetEnvironmentVariable("SOKO_PEA") != null;
    // SOKO_PEA=k: children with priority <= P + k are added right away, only the worse ones are deferred
    public static readonly int PartialExpansionSlack = int.TryParse(Environment.GetEnvironmentVariable("SOKO_PEA"), out var k) ? k : 0;
    // SOKO_PEA_CLAIM=1: the deferred children are added to the visited table right away (so another parent can't take
    // them, as without partial expansion), only the queue entries are deferred. When the parent comes back, it recognizes
    // its own deferred children by the move stored for them (only this parent leads to a state with that push).
    public static readonly bool PartialExpansionClaim = Environment.GetEnvironmentVariable("SOKO_PEA_CLAIM") != null;

    /// <summary>Creates the solver for the level, with the smallest queue entry that holds its packed states.</summary>
    public static Solver Create(Level level, bool deterministic)
    {
        var codec = new StateCodec(level);
        int words = 1 + (codec.StateBits + 31) / 32;
        return words switch
        {
            <= 3 => Make<Entry12>(level, codec, deterministic),
            4 => Make<Entry16>(level, codec, deterministic),
            5 => Make<Entry20>(level, codec, deterministic),
            6 => Make<Entry24>(level, codec, deterministic),
            7 or 8 => Make<Entry32>(level, codec, deterministic),
            _ => throw new NotSupportedException($"Packed state too big ({codec.StateBits} bits)"),
        };
    }

    private static Solver Make<TEntry>(Level level, StateCodec codec, bool deterministic) where TEntry : struct =>
        deterministic ? new DeterministicSolver<TEntry>(level, codec) : new Solver<TEntry>(level, codec);

    public abstract Task Solve();
    public abstract void RequestStop();
    /// <summary>
    /// The solution as a list of push moves in order (Move.BoxPos = the box's position before the push), null if there is none.
    /// </summary>
    public abstract List<Move> GetSolutionPushes();
    public abstract void PrintSolution();

    // statistics
    public abstract int ForwardQueueCount { get; }
    public abstract int BackwardQueueCount { get; }
    public abstract int ForwardVisitedCount { get; }
    public abstract int BackwardVisitedCount { get; }
    public abstract int ForwardMaxPriority { get; }
    public abstract int BackwardMaxPriority { get; }
    /// <summary>e.g. "queue entry 12 B (state 46 bits)"</summary>
    public abstract string Describe { get; }
    /// <summary>The number of expanded states, only for the deterministic solver.</summary>
    public virtual (long forward, long backward)? DeterministicExpansions => null;
    /// <summary>More counters, only for the deterministic solver (heuristic calls, parents put back by partial expansion).</summary>
    public virtual string DeterministicDetails => null;
    /// <summary>How full the visited tables are (states / slots), forward and backward. They double at 0.9.</summary>
    public abstract (double forward, double backward) VisitedFill { get; }
    /// <summary>The memory wipe keeps the memory in budget (then Program's hard guard is off).</summary>
    public virtual bool MemoryWipeEnabled { get; protected set; }
    /// <summary>While a memory wipe runs: its phase, progress and time so far (for the status line), otherwise null.</summary>
    public virtual string WipeProgress => null;
    /// <summary>Deadlock patterns learned and children pruned by them (null if off).</summary>
    public virtual string DeadlockPatternStats => null;
}

public partial class Solver<TEntry>(Level level, StateCodec codec) : Solver where TEntry : struct
{
    protected readonly Level level = level;
    protected readonly StateCodec codec = codec;

    private SolutionIndicator solutionIndicator;
    private ulong startStateZ;
    private List<ulong> endStateZs;

    public StateTable forwardVisitedStates;
    public StateTable backwardVisitedStates;

    public ConcurrentBucketedPriorityQueue<TEntry> statesToProcess;
    public ConcurrentBucketedPriorityQueue<TEntry> statesToProcessBck;
    public DeadlockPatternStore deadlockPatterns;      // null if DeadlockPatterns is off
    private ForwardSolverThread[] forwardThreads;

    // overridden by DeterministicSolver
    protected virtual int ForwardThreadCount => NumSolverThreadsPerSide;
    protected virtual int BackwardThreadCount => NumSolverThreadsPerSide;
    protected virtual bool UseLowestPriorityDetector => true;

    public override string DeadlockPatternStats => deadlockPatterns == null ? null :
        $"{deadlockPatterns.Count:N0} learned, {(forwardThreads ?? []).Sum(t => t.PatternMatches):N0} children pruned";
    public override int ForwardQueueCount => statesToProcess.Count;
    public override int BackwardQueueCount => statesToProcessBck.Count;
    public override int ForwardVisitedCount => forwardVisitedStates.Count;
    public override int BackwardVisitedCount => backwardVisitedStates.Count;
    public override int ForwardMaxPriority => statesToProcess.buckets.Count;
    public override int BackwardMaxPriority => statesToProcessBck.buckets.Count;
    public override string Describe => $"queue entry {QueueEntry<TEntry>.Words * 4} B (state {codec.StateBits} bits)" + (PartialExpansion ? $", partial expansion (slack {PartialExpansionSlack}{(PartialExpansionClaim ? ", claim" : "")})" : "");
    public override (double forward, double backward) VisitedFill =>
        ((double)forwardVisitedStates.Count / forwardVisitedStates.Capacity, (double)backwardVisitedStates.Count / backwardVisitedStates.Capacity);

    public override Task Solve()
    {
        var (fwdSolvers, bckSolvers) = Setup();
        StartMemoryWipeWatcher();
        return Run(fwdSolvers, bckSolvers);
    }

    /// <summary>Runs the solver threads until a solution is found (or a stop is requested).</summary>
    protected virtual Task Run(ForwardSolverThread[] fwdSolvers, BackwardSolverThread[] bckSolvers)
    {
        return Task.WhenAll([
            .. fwdSolvers.Select(solver => RunSolverLoop(solver.SolveForwardOneStep, solver.FlushHeld)),
            .. bckSolvers.Select(solver => RunSolverLoop(solver.SolveReverseOneStep, solver.FlushHeld)),
        ]);
    }

    protected bool Finished => solutionIndicator.commonState != 0 || stopRequested;

    /// <summary>Creates the tables, the queues with the start/end states, and the solver threads (objects).</summary>
    private (ForwardSolverThread[], BackwardSolverThread[]) Setup()
    {
        // Level.DirOffset is static: make sure it belongs to this level (goal room packing creates other levels)
        Level.DirOffset = [-1, 1, -level.width, level.width];

        solutionIndicator = new SolutionIndicator();

        forwardVisitedStates = new StateTable(8 << 20);    // 8M slots
        backwardVisitedStates = new StateTable(8 << 20);

        statesToProcess = new(lowestPriorityDetector: UseLowestPriorityDetector);
        statesToProcessBck = new(lowestPriorityDetector: UseLowestPriorityDetector);

        deadlockPatterns = DeadlockPatterns ? new DeadlockPatternStore(level.table.Length) : null;

        var fwdSolvers = new ForwardSolverThread[ForwardThreadCount];
        var bckSolvers = new BackwardSolverThread[BackwardThreadCount];

        // the start state
        var startState = new State(level, level.boxPositions, level.playerPosition);
        startStateZ = startState.GetZHash();
        forwardVisitedStates.TryAdd(startStateZ, default);   // the root's move is (0, 0)

        int pushDistance = startState.GetHeuristicPushDistance();
        if (pushDistance >= HeuristicDistances.Unreachable)
        {
            throw new InvalidOperationException($"Could not find a suitable box-goal pairing from start position, pushDistance={pushDistance}");
        }
        statesToProcess.Enqueue(QueueEntry<TEntry>.Make(codec, startState, 0), pushDistance);

        for (int i = 0; i < fwdSolvers.Length; i++)
            fwdSolvers[i] = new ForwardSolverThread(this, new State(startState));

        // the end states: all boxes on goals, one for each area the player can be in
        endStateZs = [];
        State firstEndState = null;
        foreach (var endPlayerPos in GenerateEndPlayerPositions())
        {
            var endState = new State(level, level.goalPositions, endPlayerPos);
            var endStateZ = endState.GetZHash();
            backwardVisitedStates.TryAdd(endStateZ, default);

            int pullDistance = endState.GetHeuristicPullDistance();
            if (pullDistance >= HeuristicDistances.Unreachable)
            {
                throw new InvalidOperationException($"Could not find a suitable box-goal pairing from end position, pullDistance={pullDistance}");
            }
            statesToProcessBck.Enqueue(QueueEntry<TEntry>.Make(codec, endState, 0), pullDistance);
            endStateZs.Add(endStateZ);
            firstEndState ??= endState;
        }

        // any state works as the thread's working state: every expansion loads its state from the queue entry
        for (int i = 0; i < bckSolvers.Length; i++)
            bckSolvers[i] = new BackwardSolverThread(this, new State(firstEndState));
        forwardThreads = fwdSolvers;

        return (fwdSolvers, bckSolvers);
    }

    // set when a solver thread fails (or from outside, e.g. out of memory): all solver threads stop
    private volatile bool stopRequested = false;

    /*
     * Exhaustion: a side whose queue is empty, while none of its threads is expanding a state or holding a child, has
     * nothing left to search: the solver stops and reports that it found no solution. (Not "there is none": a memory
     * wipe may have dropped states, and in theory a hash collision can hide one.)
     * busy = the side's threads in the middle of a step or holding a child. A thread increments it BEFORE it dequeues,
     * and the check reads busy BEFORE the queue count: so a thread that just took the last state can't be missed.
     */
    private int fwdBusy, bckBusy;
    private volatile string exhaustedSide;

    private void CheckExhausted(ref int busy, ConcurrentBucketedPriorityQueue<TEntry> queue, string side)
    {
        if (Volatile.Read(ref busy) == 0 && queue.Count == 0 && solutionIndicator.commonState == 0)
        {
            exhaustedSide = side;
            stopRequested = true;
        }
    }

    public override void RequestStop() => stopRequested = true;

    private Task RunSolverLoop(Action step, Action flushHeld)
    {
        return Task.Run(() =>
        {
            try
            {
                while (solutionIndicator.commonState == 0 && !stopRequested)
                {
                    if (pauseRequested) { PauseHere(flushHeld); continue; }
                    step();
                }
            }
            catch
            {
                // without this, the other threads would keep running (forever if this side was needed to find the solution),
                // and Task.WhenAll would only report the exception after all of them finished
                stopRequested = true;
                throw;
            }
        });
    }

    /// <summary>The thread whose CAS wins stores the meeting state (packed), the solution is rebuilt from it.</summary>
    private void FoundMeetingState(ulong zHash, State state)
    {
        if (Interlocked.CompareExchange(ref solutionIndicator.commonState, zHash, 0) == 0)
        {
            var e = QueueEntry<TEntry>.Make(codec, state, 0);
            solutionIndicator.commonPacked = QueueEntry<TEntry>.AsWords(ref e).ToArray();
        }
    }

    /** returns minimum indexes for each player-reachable area */
    private int[] GenerateEndPlayerPositions()
    {
        var table = new int[level.table.Length];
        for (var i = 0; i < table.Length; i++)
        {
            // at the end state, all boxes are on goal positions
            table[i] = level.table[i].has(Cell.Wall | Cell.Goal) ? 1 : 0;
        }

        var playerPositions = new List<int>();

        for (var i = 0; i < table.Length; i++)
        {
            if (table[i] == 0)
            {
                // an area the player can't reach from the start (a pocket sealed off by walls) can't be part of a solution
                if (codec.IsPlayerCell(i)) playerPositions.Add(i);
                Filler.FillBoundsCheck(table, level.width, i, value => value == 0, 1);
            }
        }

        return [..playerPositions];
    }

    // ------------------------------------------------------------------------------------------------------ solution

    public override List<Move> GetSolutionPushes()
    {
        if (solutionIndicator.commonState == 0) return null;
        var (forwardSteps, backwardSteps) = CollectSolutionSteps();
        forwardSteps.Reverse();
        return [.. forwardSteps, .. backwardSteps];
    }

    /// <summary>
    /// The visited tables only store the move that led to each state, not the parent. Starting from the meeting state
    /// (packed by the thread that found it), the parents are recomputed: look up the move, undo it, hash the state.
    /// forwardSteps: from the meeting state back to the start (reversed order!), backwardSteps: from the meeting state to
    /// an end state. The backward steps are stored as pull moves, they are replayed as pushes.
    /// </summary>
    private (List<Move> forwardSteps, List<Move> backwardSteps) CollectSolutionSteps()
    {
        var forwardSteps = new List<Move>();
        var state = LoadPacked(solutionIndicator.commonPacked);
        var z = solutionIndicator.commonState;
        while (z != startStateZ)
        {
            var move = new Move { encoded = forwardVisitedStates[z] };
            // the indexer returns default (0, 0) for a missing state; the loop guard catches a cycle
            if (move.encoded == 0 || forwardSteps.Count > forwardVisitedStates.Count)
                throw new InvalidOperationException($"Broken forward chain at state {z:X} after {forwardSteps.Count} steps");
            forwardSteps.Add(move);
            state.ApplyMove(move, pull: true);       // undo the push
            z = state.GetZHash();
        }

        var backwardSteps = new List<Move>();
        state = LoadPacked(solutionIndicator.commonPacked);
        z = solutionIndicator.commonState;
        while (!endStateZs.Contains(z))
        {
            var move = new Move { encoded = backwardVisitedStates[z] };
            if (move.encoded == 0 || backwardSteps.Count > backwardVisitedStates.Count)
                throw new InvalidOperationException($"Broken backward chain at state {z:X} after {backwardSteps.Count} steps");
            backwardSteps.Add(move);
            state.ApplyMove(move, pull: false);      // undo the pull
            z = state.GetZHash();
        }
        return (forwardSteps, backwardSteps);
    }

    private State LoadPacked(uint[] packed)
    {
        var state = new State(level, level.boxPositions, level.playerPosition);
        var boxes = new int[codec.NumBoxes];
        codec.Unpack(packed, boxes, out int player);
        state.Load(boxes, player);
        return state;
    }

    public override void PrintSolution()
    {
        if (solutionIndicator.commonState == 0)
        {
            if (exhaustedSide != null) Console.WriteLine($"No solution found (the {exhaustedSide} search ran out of states)");
            return;
        }

        var (forwardSteps, backwardSteps) = CollectSolutionSteps();
        forwardSteps.Reverse();

        // replay all pushes from the start; the backward steps continue from the meeting state
        var replay = new State(level, level.boxPositions, level.playerPosition);
        var playerPos = level.playerPosition;
        var sb = new StringBuilder();
        foreach (var move in forwardSteps.Concat(backwardSteps))
        {
            sb.Append(replay.FindPlayerPath(playerPos, move));
            sb.Append(Move.PushCodeForDirection[move.Direction]);
            replay.ApplyPushMove(move);
            // after a push the player stands where the box was
            // (reachable.playerPosition is the normalized/min position of the area, not the actual one)
            playerPos = move.BoxPos;
        }
        string solution = sb.ToString();

        int pushCount = forwardSteps.Count + backwardSteps.Count;
        Console.WriteLine($"{pushCount} (F/B:{forwardSteps.Count}/{backwardSteps.Count}) pushes, {solution.Length - pushCount} moves");
        Console.WriteLine(solution);

        var error = SolutionVerifier.Verify(level, solution);
        Console.WriteLine(error == null ? "OK" : $"WRONG: {error}");
    }

    // ------------------------------------------------------------------------------------------------------ threads

    /// <summary>
    /// Loads the state of a queue entry into the thread's working state, and returns the move that led to it (from the
    /// visited table: tunnels and the same-box rule need it). Replaces the walk in the search tree (MoveStateInto).
    /// </summary>
    private static Move LoadEntry(StateCodec codec, ref TEntry entry, State state, int[] boxes, StateTable visited)
    {
        codec.Unpack(QueueEntry<TEntry>.AsWords(ref entry), boxes, out int player);
        state.Load(boxes, player);
        return new Move { encoded = visited[state.GetZHash()] };
    }

    protected class ForwardSolverThread(Solver<TEntry> solver, State fwdState)
    {
        readonly StateCodec codec = solver.codec;
        readonly ConcurrentBucketedPriorityQueue<TEntry> statesToProcess = solver.statesToProcess;
        readonly StateTable forwardVisitedStates = solver.forwardVisitedStates;
        readonly StateTable backwardVisitedStates = solver.backwardVisitedStates;
        readonly Move[] moves = new Move[fwdState.MaxMoves];   // reused for every expansion, no allocation
        readonly int[] boxes = new int[fwdState.BoxList.Length];
        readonly PICorralPruner piCorral = new(fwdState.Level, solver.deadlockPatterns);
        readonly DeadlockPatternStore deadlockPatterns = solver.deadlockPatterns;
        public long PatternMatches;

        // The best child of the last expansion, kept for this thread instead of going through the queue (see the end of
        // SolveForwardOneStep). Expanding it next only needs applying its move (the working state is its parent), and
        // saves an Enqueue + Dequeue.
        bool hasNext = false;
        TEntry next;
        Move nextMove;
        int nextPriority;

        public long Expansions;     // states expanded by this thread (with partial expansion: incl. the repeated ones)
        public long HeuristicCalls;
        public long Requeues;       // partial expansion: parents put back into the queue

        /// <summary>Puts the held child (if any) back into the queue (before a pause).</summary>
        public void FlushHeld()
        {
            if (!hasNext) return;
            statesToProcess.Enqueue(next, nextPriority);
            hasNext = false;
            Interlocked.Decrement(ref solver.fwdBusy);     // it was counted as busy while holding
        }

        public void SolveForwardOneStep()
        {
            long t0 = 0;
            Prof.Start(ref t0);
            bool fromHold = hasNext;
            if (!fromHold)
            {
                Interlocked.Increment(ref solver.fwdBusy);     // before the dequeue, see CheckExhausted
                if (statesToProcess.Count == 0)
                {
                    Interlocked.Decrement(ref solver.fwdBusy);
                    solver.CheckExhausted(ref solver.fwdBusy, statesToProcess, "forward");
                    Prof.Lap(Prof.T.Idle, ref t0);
                    return;
                }
            }

            TEntry toProcess;
            int threshold;      // partial expansion: the priority this state was popped at
            if (fromHold)
            {
                toProcess = next;
                threshold = nextPriority;
                hasNext = false;
            }
            else
            {
                toProcess = statesToProcess.Dequeue(out threshold);
            }
            if (!QueueEntry<TEntry>.IsValid(ref toProcess))
            {
                // only after a dequeue (a held child is always valid): another thread took the last state
                Interlocked.Decrement(ref solver.fwdBusy);
                solver.CheckExhausted(ref solver.fwdBusy, statesToProcess, "forward");
                Prof.Lap(Prof.T.Idle, ref t0);
                return;
            }
            bool requeued = QueueEntry<TEntry>.IsRequeued(ref toProcess);
            var pushes = QueueEntry<TEntry>.Distance(ref toProcess) + 1;

            Prof.Lap(Prof.T.Dequeue, ref t0);
            Prof.Inc(Prof.C.Expansions);
            Expansions++;

            // the best child so far, held back from the queue
            bool holding = false;
            TEntry held = default;
            Move heldMove = default;
            int heldPriority = int.MaxValue;

            Move lastMove;
            if (fromHold)
            {
                // the working state is still the parent of the held child (every child move was undone)
                fwdState.ApplyMove(nextMove, pull: false);
                lastMove = nextMove;
            }
            else lastMove = LoadEntry(codec, ref toProcess, fwdState, boxes, forwardVisitedStates);
            Prof.Lap(Prof.T.LoadState, ref t0);

            // tunnel: only push the same box forward (see the comment at TunnelMacros)
            bool forced = false;
            int moveCount = 0;
            if (TunnelMacros && lastMove.BoxPos != 0)   // (0, 0) = no last move (root)
            {
                var lvl = fwdState.Level;
                int dir = lastMove.Direction;
                int b = lastMove.NewBoxPos;
                if ((!lvl.table[b].has(Cell.Goal) || (lvl.sinkCorridor != null && lvl.sinkCorridor[b]))
                    && lvl.IsTunnel(b, dir) && lvl.IsTunnel(b + Level.DirOffset[dir], dir))
                {
                    moveCount = fwdState.GetPossiblePushMoves(lastMove, moves, onlyBoxPos: b, onlyDir: dir);
                    forced = moveCount > 0;
                    Prof.Inc(forced ? Prof.C.TunnelForced : Prof.C.TunnelFallback);
                }
            }
            if (!forced)
            {
                moveCount = fwdState.GetPossiblePushMoves(lastMove, moves);
                Prof.Lap(Prof.T.GenMoves, ref t0);
                if (PICorralPruning) moveCount = piCorral.Prune(fwdState, moves, moveCount);
                Prof.Lap(Prof.T.PICorral, ref t0);
            }
            fwdState.SaveReachable();   // the parent's table is valid here, restore it after each child
            Prof.Lap(Prof.T.GenMoves, ref t0);

            int minDeferred = int.MaxValue;     // partial expansion: the lowest priority of the children not added
            for (int i = 0; i < moveCount; i++)
            {
                Move move = moves[i];
                bool applied = fwdState.ApplyPushMove(move);
                if (applied && deadlockPatterns != null)
                {
                    // dead by a learned pattern? (the player stands where the box was)
                    Prof.Inc(Prof.C.PatternChecks);
                    if (deadlockPatterns.Matches(fwdState.reachable.table, move.NewBoxPos, move.BoxPos))
                    {
                        fwdState.UndoMoveRestoreReachable(move, pull: true);
                        applied = false;
                        PatternMatches++;
                        Prof.Inc(Prof.C.PatternMatched);
                    }
                }
                Prof.Lap(Prof.T.ApplyMove, ref t0);
                if (applied && PartialExpansion)
                {
                    // partial expansion (see the comment at PartialExpansion)
                    Prof.Inc(Prof.C.Children);
                    var z = fwdState.GetZHash();
                    if (PartialExpansionClaim && requeued && forwardVisitedStates.TryGetValue(z, out var stored))
                    {
                        // one of our deferred children (claimed in the visited table, not in the queue yet)?
                        if (stored == move.encoded)
                        {
                            int pushDistance = fwdState.GetHeuristicPushDistance();
                            HeuristicCalls++;
                            int distance = pushes + (move.IsSameBoxAsBefore ? 0 : PunishNotSameBox);
                            int priority = pushDistance * HeuristicWeight + distance;
                            if (pushDistance >= HeuristicDistances.Unreachable || priority < threshold) { }    // dead, or queued in an earlier round
                            else if (priority > threshold + PartialExpansionSlack) minDeferred = Math.Min(minDeferred, priority);
                            else
                            {
                                var item = QueueEntry<TEntry>.Make(codec, fwdState, distance);
                                if (priority < heldPriority)
                                {
                                    if (holding) statesToProcess.Enqueue(held, heldPriority);
                                    held = item;
                                    heldMove = move;
                                    heldPriority = priority;
                                    holding = true;
                                }
                                else statesToProcess.Enqueue(item, priority);
                            }
                        }
                    }
                    else if (!forwardVisitedStates.ContainsKey(z))
                    {
                        if (backwardVisitedStates.ContainsKey(z))
                        {
                            if (forwardVisitedStates.TryAdd(z, move.encoded)) { solver.FoundMeetingState(z, fwdState); return; }
                        }
                        else
                        {
                            int pushDistance = fwdState.GetHeuristicPushDistance();
                            HeuristicCalls++;
                            if (pushDistance >= HeuristicDistances.Unreachable)
                            {
                                forwardVisitedStates.TryAdd(z, move.encoded);   // dead: don't evaluate it again
                            }
                            else
                            {
                                int distance = pushes + (move.IsSameBoxAsBefore ? 0 : PunishNotSameBox);
                                int priority = pushDistance * HeuristicWeight + distance;
                                if (priority > threshold + PartialExpansionSlack)
                                {
                                    // deferred (with PartialExpansionClaim: claimed in the visited table, unless another parent has it)
                                    if (!PartialExpansionClaim || forwardVisitedStates.TryAdd(z, move.encoded)) minDeferred = Math.Min(minDeferred, priority);
                                }
                                else if (forwardVisitedStates.TryAdd(z, move.encoded))
                                {
                                    var item = QueueEntry<TEntry>.Make(codec, fwdState, distance);
                                    if (priority < heldPriority)
                                    {
                                        if (holding) statesToProcess.Enqueue(held, heldPriority);
                                        held = item;
                                        heldMove = move;
                                        heldPriority = priority;
                                        holding = true;
                                    }
                                    else statesToProcess.Enqueue(item, priority);
                                }
                            }
                        }
                    }
                    fwdState.UndoMoveRestoreReachable(move, pull: true);
                    Prof.Lap(Prof.T.Heuristic, ref t0);
                }
                else if (applied)
                {
                    Prof.Inc(Prof.C.Children);
                    var newZHash = fwdState.GetZHash();
                    Prof.Lap(Prof.T.ZHash, ref t0);

                    bool added = forwardVisitedStates.TryAdd(newZHash, move.encoded);
                    Prof.Lap(Prof.T.VisitedTryAdd, ref t0);
                    if (added)
                    {
                        bool met = backwardVisitedStates.ContainsKey(newZHash);
                        Prof.Lap(Prof.T.OtherContains, ref t0);
                        if (met)
                        {
                            solver.FoundMeetingState(newZHash, fwdState);
                            return;
                        }

                        int pushDistance = fwdState.GetHeuristicPushDistance();
                        HeuristicCalls++;
                        Prof.Lap(Prof.T.Heuristic, ref t0);
                        if (pushDistance < HeuristicDistances.Unreachable)
                        {
                            int distance = pushes + (move.IsSameBoxAsBefore ? 0 : PunishNotSameBox);
                            int priority = pushDistance * HeuristicWeight + distance;
                            var item = QueueEntry<TEntry>.Make(codec, fwdState, distance);

                            // hold back the best child, enqueue the rest
                            if (priority < heldPriority)
                            {
                                if (holding) statesToProcess.Enqueue(held, heldPriority);
                                held = item;
                                heldMove = move;
                                heldPriority = priority;
                                holding = true;
                            }
                            else
                            {
                                statesToProcess.Enqueue(item, priority);
                            }
                            Prof.Lap(Prof.T.Enqueue, ref t0);
                        }
                    }
                    // revert the move
                    fwdState.UndoMoveRestoreReachable(move, pull: true);
                    Prof.Lap(Prof.T.RevertMove, ref t0);
                }
            }

            // partial expansion: come back for the children that weren't added
            if (minDeferred != int.MaxValue)
            {
                statesToProcess.Enqueue(QueueEntry<TEntry>.AsRequeued(toProcess), minDeferred);
                Requeues++;
            }

            // Expand the best child next, if nothing better is waiting in the queue (lowestPriority is a hint, it can
            // be a bit off, which only means we keep the child a bit less or more often). Otherwise it goes to the queue.
            if (holding)
            {
                if (forced || heldPriority <= Volatile.Read(ref statesToProcess.lowestPriority) + HoldSlack || statesToProcess.Count == 0)
                {
                    next = held;
                    nextMove = heldMove;
                    nextPriority = heldPriority;
                    hasNext = true;
                    Prof.Inc(Prof.C.ChildKept);
                }
                else
                {
                    statesToProcess.Enqueue(held, heldPriority);
                    Prof.Inc(Prof.C.ChildNotKept);
                }
                Prof.Lap(Prof.T.Enqueue, ref t0);
            }
            if (!hasNext) Interlocked.Decrement(ref solver.fwdBusy);     // not holding a child: this thread is done
        }
    }

    protected class BackwardSolverThread(Solver<TEntry> solver, State bckState)
    {
        readonly StateCodec codec = solver.codec;
        readonly ConcurrentBucketedPriorityQueue<TEntry> statesToProcessBck = solver.statesToProcessBck;
        readonly StateTable forwardVisitedStates = solver.forwardVisitedStates;
        readonly StateTable backwardVisitedStates = solver.backwardVisitedStates;
        readonly Move[] moves = new Move[bckState.MaxMoves];   // reused for every expansion, no allocation
        readonly int[] boxes = new int[bckState.BoxList.Length];
        readonly PICorralPruner piCorral = new(bckState.Level);

        // The best child of the last expansion, kept for this thread instead of going through the queue (see the end of
        // SolveReverseOneStep). Expanding it next only needs applying its move, and saves an Enqueue + Dequeue.
        bool hasNext = false;
        TEntry next;
        Move nextMove;
        int nextPriority;

        public long Expansions;     // states expanded by this thread (with partial expansion: incl. the repeated ones)
        public long HeuristicCalls;
        public long Requeues;       // partial expansion: parents put back into the queue

        /// <summary>Puts the held child (if any) back into the queue (before a pause).</summary>
        public void FlushHeld()
        {
            if (!hasNext) return;
            statesToProcessBck.Enqueue(next, nextPriority);
            hasNext = false;
            Interlocked.Decrement(ref solver.bckBusy);     // it was counted as busy while holding
        }

        public void SolveReverseOneStep()
        {
            long t0 = 0;
            Prof.Start(ref t0);
            bool fromHold = hasNext;
            if (!fromHold)
            {
                Interlocked.Increment(ref solver.bckBusy);     // before the dequeue, see CheckExhausted
                if (statesToProcessBck.Count == 0)
                {
                    Interlocked.Decrement(ref solver.bckBusy);
                    solver.CheckExhausted(ref solver.bckBusy, statesToProcessBck, "backward");
                    Prof.Lap(Prof.T.Idle, ref t0);
                    return;
                }
            }

            TEntry toProcess;
            int threshold;      // partial expansion: the priority this state was popped at
            if (fromHold)
            {
                toProcess = next;
                threshold = nextPriority;
                hasNext = false;
            }
            else
            {
                toProcess = statesToProcessBck.Dequeue(out threshold);
            }
            if (!QueueEntry<TEntry>.IsValid(ref toProcess))
            {
                // only after a dequeue (a held child is always valid): another thread took the last state
                Interlocked.Decrement(ref solver.bckBusy);
                solver.CheckExhausted(ref solver.bckBusy, statesToProcessBck, "backward");
                Prof.Lap(Prof.T.Idle, ref t0);
                return;
            }
            bool requeued = QueueEntry<TEntry>.IsRequeued(ref toProcess);
            var pulls = QueueEntry<TEntry>.Distance(ref toProcess) + 1;

            Prof.Lap(Prof.T.Dequeue, ref t0);
            Prof.Inc(Prof.C.Expansions);
            Expansions++;

            // the best child so far, held back from the queue
            bool holding = false;
            TEntry held = default;
            Move heldMove = default;
            int heldPriority = int.MaxValue;

            Move lastMove;
            if (fromHold)
            {
                // the working state is still the parent of the held child (every child move was undone)
                bckState.ApplyMove(nextMove, pull: true);
                lastMove = nextMove;
            }
            else lastMove = LoadEntry(codec, ref toProcess, bckState, boxes, backwardVisitedStates);
            Prof.Lap(Prof.T.LoadState, ref t0);

            // tunnel: only pull the same box further (see the comment at TunnelMacros)
            bool forced = false;
            int moveCount = 0;
            if (TunnelMacros && lastMove.BoxPos != 0)   // (0, 0) = no last move (root)
            {
                var lvl = bckState.Level;
                int dir = lastMove.Direction;
                int b = lastMove.BoxPos;                  // a pull's BoxPos is the box's new (= current) position
                int next = b - Level.DirOffset[dir];      // the pull moves the box by -DirOffset[dir]
                if (!lvl.table[b].has(Cell.Box) && lvl.IsTunnel(b, dir) && lvl.IsTunnel(next, dir))
                {
                    moveCount = bckState.GetPossiblePullMoves(lastMove, moves, onlyBoxPos: b, onlyDir: dir);
                    forced = moveCount > 0;
                    Prof.Inc(forced ? Prof.C.TunnelForced : Prof.C.TunnelFallback);
                }
            }
            if (!forced) moveCount = bckState.GetPossiblePullMoves(lastMove, moves);
            bckState.SaveReachable();   // the parent's table is valid here, restore it after each child
            Prof.Lap(Prof.T.GenMoves, ref t0);

            int minDeferred = int.MaxValue;     // partial expansion: the lowest priority of the children not added
            for (int i = 0; i < moveCount; i++)
            {
                Move move = moves[i];
                bool applied = bckState.ApplyPullMove(move);
                Prof.Lap(Prof.T.ApplyMove, ref t0);
                if (applied && PartialExpansion)
                {
                    // partial expansion (see the comment at PartialExpansion)
                    Prof.Inc(Prof.C.Children);
                    var z = bckState.GetZHash();
                    bool allowed = !PICorralPruningBackward || piCorral.Allows(bckState, move.BoxPos);
                    if (allowed && PartialExpansionClaim && requeued && backwardVisitedStates.TryGetValue(z, out var stored))
                    {
                        // one of our deferred children (claimed in the visited table, not in the queue yet)?
                        if (stored == move.encoded)
                        {
                            int pullDistance = bckState.GetHeuristicPullDistance();
                            HeuristicCalls++;
                            int distance = pulls + (move.IsSameBoxAsBefore ? 0 : PunishNotSameBox);
                            int priority = pullDistance * HeuristicWeight + distance;
                            if (pullDistance >= HeuristicDistances.Unreachable || priority < threshold) { }    // dead, or queued in an earlier round
                            else if (priority > threshold + PartialExpansionSlack) minDeferred = Math.Min(minDeferred, priority);
                            else
                            {
                                var item = QueueEntry<TEntry>.Make(codec, bckState, distance);
                                if (priority < heldPriority)
                                {
                                    if (holding) statesToProcessBck.Enqueue(held, heldPriority);
                                    held = item;
                                    heldMove = move;
                                    heldPriority = priority;
                                    holding = true;
                                }
                                else statesToProcessBck.Enqueue(item, priority);
                            }
                        }
                    }
                    else if (allowed && !backwardVisitedStates.ContainsKey(z))
                    {
                        if (forwardVisitedStates.ContainsKey(z))
                        {
                            if (backwardVisitedStates.TryAdd(z, move.encoded)) { solver.FoundMeetingState(z, bckState); return; }
                        }
                        else
                        {
                            int pullDistance = bckState.GetHeuristicPullDistance();
                            HeuristicCalls++;
                            if (pullDistance >= HeuristicDistances.Unreachable)
                            {
                                backwardVisitedStates.TryAdd(z, move.encoded);  // dead: don't evaluate it again
                            }
                            else
                            {
                                int distance = pulls + (move.IsSameBoxAsBefore ? 0 : PunishNotSameBox);
                                int priority = pullDistance * HeuristicWeight + distance;
                                if (priority > threshold + PartialExpansionSlack)
                                {
                                    // deferred (with PartialExpansionClaim: claimed in the visited table, unless another parent has it)
                                    if (!PartialExpansionClaim || backwardVisitedStates.TryAdd(z, move.encoded)) minDeferred = Math.Min(minDeferred, priority);
                                }
                                else if (backwardVisitedStates.TryAdd(z, move.encoded))
                                {
                                    var item = QueueEntry<TEntry>.Make(codec, bckState, distance);
                                    if (priority < heldPriority)
                                    {
                                        if (holding) statesToProcessBck.Enqueue(held, heldPriority);
                                        held = item;
                                        heldMove = move;
                                        heldPriority = priority;
                                        holding = true;
                                    }
                                    else statesToProcessBck.Enqueue(item, priority);
                                }
                            }
                        }
                    }
                    bckState.UndoMoveRestoreReachable(move, pull: false);
                    Prof.Lap(Prof.T.Heuristic, ref t0);
                }
                else if (applied)
                {
                    Prof.Inc(Prof.C.Children);
                    var newZHash = bckState.GetZHash();
                    Prof.Lap(Prof.T.ZHash, ref t0);

                    // the forward search wouldn't push this box from the new state (PI-corral): not needed as a predecessor
                    bool allowed = !PICorralPruningBackward || piCorral.Allows(bckState, move.BoxPos);
                    if (!allowed) Prof.Inc(Prof.C.PICorralBackwardPruned);
                    bool added = allowed && backwardVisitedStates.TryAdd(newZHash, move.encoded);
                    Prof.Lap(Prof.T.VisitedTryAdd, ref t0);
                    if (added)
                    {
                        bool met = forwardVisitedStates.ContainsKey(newZHash);
                        Prof.Lap(Prof.T.OtherContains, ref t0);
                        if (met)
                        {
                            solver.FoundMeetingState(newZHash, bckState);
                            return;
                        }
                        int pullDistance = bckState.GetHeuristicPullDistance();
                        HeuristicCalls++;
                        Prof.Lap(Prof.T.Heuristic, ref t0);
                        if (pullDistance < HeuristicDistances.Unreachable)
                        {
                            int distance = pulls + (move.IsSameBoxAsBefore ? 0 : PunishNotSameBox);
                            int priority = pullDistance * HeuristicWeight + distance;
                            var item = QueueEntry<TEntry>.Make(codec, bckState, distance);

                            // hold back the best child, enqueue the rest
                            if (priority < heldPriority)
                            {
                                if (holding) statesToProcessBck.Enqueue(held, heldPriority);
                                held = item;
                                heldMove = move;
                                heldPriority = priority;
                                holding = true;
                            }
                            else
                            {
                                statesToProcessBck.Enqueue(item, priority);
                            }
                            Prof.Lap(Prof.T.Enqueue, ref t0);
                        }
                    }
                    bckState.UndoMoveRestoreReachable(move, pull: false);
                    Prof.Lap(Prof.T.RevertMove, ref t0);
                }
            }

            // partial expansion: come back for the children that weren't added
            if (minDeferred != int.MaxValue)
            {
                statesToProcessBck.Enqueue(QueueEntry<TEntry>.AsRequeued(toProcess), minDeferred);
                Requeues++;
            }

            // Expand the best child next, if nothing better is waiting in the queue (lowestPriority is a hint, it can
            // be a bit off, which only means we keep the child a bit less or more often). Otherwise it goes to the queue.
            if (holding)
            {
                if (forced || heldPriority <= Volatile.Read(ref statesToProcessBck.lowestPriority) + HoldSlack || statesToProcessBck.Count == 0)
                {
                    next = held;
                    nextMove = heldMove;
                    nextPriority = heldPriority;
                    hasNext = true;
                    Prof.Inc(Prof.C.ChildKept);
                }
                else
                {
                    statesToProcessBck.Enqueue(held, heldPriority);
                    Prof.Inc(Prof.C.ChildNotKept);
                }
                Prof.Lap(Prof.T.Enqueue, ref t0);
            }
            if (!hasNext) Interlocked.Decrement(ref solver.bckBusy);     // not holding a child: this thread is done
        }
    }

}       /// Solver
