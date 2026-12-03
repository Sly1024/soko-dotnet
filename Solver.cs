using System.Text;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Linq;
using System.Threading;
using soko.Collections;

namespace soko;

// using StateTable = Dictionary<ulong, HashState>;
using StateTable = CompactHashTable<HashState>;
using StateTableBack = CompactHashTable<HashState>;

using StatesToProcess = ConcurrentBucketedPriorityQueue<ToProcess>;
using StatesToProcessBck = ConcurrentBucketedPriorityQueue<ToProcessBck>;
// using StatesToProcess = PriorityQueue<ToProcess, int>;
// using StatesToProcessBck = PriorityQueue<ToProcessBck, int>;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct HashState {
    public ulong zHash;
    public Move move;
    // converts a (ulong, Move) tuple to HashState
    public static implicit operator HashState((ulong z, Move m) tuple) => new HashState { zHash = tuple.z, move = tuple.m };
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ToProcess
{
    public ulong state;
    // public int moveIdx;
    public int distance;
}
/// <summary>
/// A backward queue entry: 12 bytes (like ToProcess) instead of 16 - the distance and the end state index share one uint.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ToProcessBck
{
    public const int MaxDistance = (1 << 24) - 1;   // g (pulls + same-box penalties) stays below ~2000 in practice
    public const int MaxBckStates = 1 << 8;         // end states = player areas of the solved position (1-8 in our levels)

    public ulong state;
    private uint packed;                            // distance << 8 | bckStateIdx

    public int distance
    {
        readonly get => (int)(packed >> 8);
        init
        {
            if ((uint)value > MaxDistance) throw new OverflowException($"ToProcessBck.distance out of range: {value}");
            packed = (packed & 0xFF) | ((uint)value << 8);
        }
    }

    public byte bckStateIdx
    {
        readonly get => (byte)packed;
        init => packed = (packed & ~0xFFu) | value;
    }
}

public class SolutionIndicator
{
    public ulong commonState = 0;
}

public partial class Solver(Level level)
{

    private SolutionIndicator solutionIndicator;
    private ulong startStateZ;
    private List<ulong> endStateZs;

    private State fwdState;
    private List<State> bckStates;

    public StateTable forwardVisitedStates;
    public StateTableBack backwardVisitedStates;


    public StatesToProcess statesToProcess;
    public StatesToProcessBck statesToProcessBck;

    public static readonly int NumSolverThreadsPerSide = 6;  //(Environment.ProcessorCount-2) / 2;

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
    // The backward search could drop predecessors from which the forward search (with PI-corral pruning) wouldn't push
    // the box: valid, but those are exactly the states the forward search visits all the time, so the two searches meet
    // later. orig_4: not solved in 400s (forward search 233M states) instead of 43s. Off.
    public static readonly bool PICorralPruningBackward = false;

    // overridden by DeterministicSolver
    protected virtual int ForwardThreadCount => NumSolverThreadsPerSide;
    protected virtual int BackwardThreadCount => NumSolverThreadsPerSide;
    protected virtual bool UseLowestPriorityDetector => true;

    public Task Solve()
    {
        var (fwdSolvers, bckSolvers) = Setup();
        return Run(fwdSolvers, bckSolvers);
    }

    /// <summary>Runs the solver threads until a solution is found (or a stop is requested).</summary>
    protected virtual Task Run(ForwardSolverThread[] fwdSolvers, BackwardSolverThread[] bckSolvers)
    {
        return Task.WhenAll([
            .. fwdSolvers.Select(solver => RunSolverLoop(solver.SolveForwardOneStep)),
            .. bckSolvers.Select(solver => RunSolverLoop(solver.SolveReverseOneStep)),
        ]);
    }

    protected bool Finished => solutionIndicator.commonState != 0 || stopRequested;

    /// <summary>Creates the tables, the queues with the start/end states, and the solver threads (objects).</summary>
    private (ForwardSolverThread[], BackwardSolverThread[]) Setup()
    {
        // Level.DirOffset is static: make sure it belongs to this level (goal room packing creates other levels)
        Level.DirOffset = [-1, 1, -level.width, level.width];

        solutionIndicator = new SolutionIndicator();

        forwardVisitedStates = new StateTable(8 << 20);    // 16M slots
        backwardVisitedStates = new StateTableBack(8 << 20);

        statesToProcess = new StatesToProcess(lowestPriorityDetector: UseLowestPriorityDetector);
        statesToProcessBck = new StatesToProcessBck(lowestPriorityDetector: UseLowestPriorityDetector);

        var fwdSolvers = new ForwardSolverThread[ForwardThreadCount];
        var bckSolvers = new BackwardSolverThread[BackwardThreadCount];

        // prepare fwd states
        var state = new State(level, level.boxPositions, level.playerPosition);

        startStateZ = state.GetZHash();
        forwardVisitedStates.TryAdd(startStateZ, new HashState());  // parent of the root is "null" (zeros)

        fwdState = state;
        int pushDistance = fwdState.GetHeuristicPushDistance();

        if (pushDistance >= HeuristicDistances.Unreachable)
        {
            throw new InvalidOperationException($"Could not find a suitable box-goal pairing from start position, pushDistance={pushDistance}");
        }

        statesToProcess.Enqueue(new ToProcess
        {
            state = startStateZ,
            // moveIdx = fwdState.InsertPossiblePushMovesInto(movesFwd, (0, 0)), // cameFrom.IsBoxOtherSideReachable == false
            distance = 0
        }, pushDistance);


        for (int i = 0; i < fwdSolvers.Length; i++)
            fwdSolvers[i] = new ForwardSolverThread(new State(fwdState), statesToProcess, forwardVisitedStates, backwardVisitedStates, solutionIndicator);

        // prepare bck states
        endStateZs = [];
        bckStates = [];

        var endPlayerPositions = GenerateEndPlayerPositions();
        if (endPlayerPositions.Length > ToProcessBck.MaxBckStates)
            throw new InvalidOperationException($"Too many end states ({endPlayerPositions.Length}), at most {ToProcessBck.MaxBckStates} fit in ToProcessBck");
        foreach (var endPlayerPos in endPlayerPositions)
        {
            var endState = new State(level, level.goalPositions, endPlayerPos);
            var endStateZ = endState.GetZHash();

            backwardVisitedStates.TryAdd(endStateZ, new HashState());
            // forwardVisitedStates.TryAdd(endStateZ, (0, new Move { BackwardStateBit = true }), out var _);

            int pullDistance = endState.GetHeuristicPullDistance();

            if (pullDistance >= HeuristicDistances.Unreachable)
            {
                throw new InvalidOperationException($"Could not find a suitable box-goal pairing from end position, pullDistance={pullDistance}");
            }

            statesToProcessBck.Enqueue(new ToProcessBck
            {
                bckStateIdx = (byte)bckStates.Count,
                state = endStateZ,
                // moveIdx = endState.GetPossiblePullMoves(movesBck, (0, 0)), // cameFrom.IsBoxOtherSideReachable == false
                distance = 0
            }, pullDistance);
            endStateZs.Add(endStateZ);
            bckStates.Add(endState);
        }

        for (int i = 0; i < bckSolvers.Length; i++)
            bckSolvers[i] = new BackwardSolverThread([.. bckStates.Select(s => new State(s))], statesToProcessBck, forwardVisitedStates, backwardVisitedStates, solutionIndicator);

        return (fwdSolvers, bckSolvers);
    }

    // set when a solver thread fails (or from outside, e.g. out of memory): all solver threads stop
    private volatile bool stopRequested = false;

    public void RequestStop() => stopRequested = true;

    private Task RunSolverLoop(Action step)
    {
        return Task.Run(() =>
        {
            try
            {
                while (solutionIndicator.commonState == 0 && !stopRequested) step();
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



    // general case: source=6, target=2
    //     5
    //    / \
    //   3   6(s)
    //  /
    // 2(t)
    // sourceAncestors: [6, 5], targetAncestors: [2, 3, 5]
    // we exclude the common state (5) from both
    // 
    private static Move? MoveStateInto(State state, ulong targetZhash, StateTable visitedStates, bool backward, DynamicList<HashState> sourceAncestors, DynamicList<HashState> targetAncestors)
    {
        var sourceZHash = state.GetZHash();
        if (sourceZHash == targetZhash) return null;

        sourceAncestors.Clear();
        targetAncestors.Clear();

        var sourceState = visitedStates[sourceZHash];
        sourceAncestors.Add((sourceZHash, sourceState.move));
        var targetState = visitedStates[targetZhash];
        targetAncestors.Add((targetZhash, targetState.move));

        while (true)
        {
            var sourcePrevZ = sourceState.zHash;
            if (sourcePrevZ != 0)
            {
                var srcInTarget = targetAncestors.FindZhash(sourcePrevZ);
                if (srcInTarget >= 0)
                {
                    // ignore items in targetAncestors after sourceState
                    targetAncestors.Truncate(srcInTarget);
                    break;
                }
                sourceState = visitedStates[sourcePrevZ];
                sourceAncestors.Add((sourcePrevZ, sourceState.move));
            }

            var targetPrevZ = targetState.zHash;
            if (targetPrevZ != 0)
            {
                var targetInSrc = sourceAncestors.FindZhash(targetPrevZ);
                if (targetInSrc >= 0)
                {
                    // ignore items in sourceAncestors after targetState
                    sourceAncestors.Truncate(targetInSrc);
                    break;
                }
                targetState = visitedStates[targetPrevZ];
                targetAncestors.Add((targetPrevZ, targetState.move));
            }
        }

        Prof.Inc(Prof.C.MoveStateIntoSteps, sourceAncestors.Count + targetAncestors.Count);

        // walk up the tree from the source to the common ancestor node
        for (var i = 0; i < sourceAncestors.Count; i++)
        {
            state.ApplyMove(sourceAncestors.items[i].move, !backward);
        }

        for (var i = targetAncestors.Count - 1; i >= 0; i--)
        {
            state.ApplyMove(targetAncestors.items[i].move, backward);
        }

        // last move
        return targetAncestors.Count > 0 ? targetAncestors.items[0].move :
                sourceAncestors.Count > 0 ? sourceAncestors.items[sourceAncestors.Count-1].move : null;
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
                playerPositions.Add(i);
                Filler.FillBoundsCheck(table, level.width, i, value => value == 0, 1);
            }
        }

        return [..playerPositions];
    }

    /// <summary>
    /// The solution as a list of push moves in order (Move.BoxPos = the box's position before the push), null if there is none.
    /// The backward steps are stored as pull moves, but they are replayed as pushes (see WriteReversedSolutionMoves).
    /// </summary>
    public List<Move> GetSolutionPushes()
    {
        if (solutionIndicator.commonState == 0) return null;
        var (forwardSteps, backwardSteps) = CollectSolutionSteps();
        forwardSteps.Reverse();
        return [.. forwardSteps.Select(s => s.move), .. backwardSteps.Select(s => s.move)];
    }

    // forwardSteps: from the common state back to the start (reversed order!), backwardSteps: from the common state to an end state
    private (List<HashState> forwardSteps, List<HashState> backwardSteps) CollectSolutionSteps()
    {
        var forwardSteps = new List<HashState>();
        var state = solutionIndicator.commonState;

        while (state != startStateZ)
        {
            var fromState = forwardVisitedStates[state];
            // a parent of 0 means the state is missing from the table (the indexer returns an empty slot's default value),
            // without this check the next lookup (key 0) would match any empty slot and loop forever
            if (fromState.zHash == 0) throw new InvalidOperationException($"Broken forward chain at state {state:X} after {forwardSteps.Count} steps");
            forwardSteps.Add(fromState);
            state = fromState.zHash;
        }

        var backwardSteps = new List<HashState>();
        state = solutionIndicator.commonState;

        while (!endStateZs.Contains(state))
        {
            var fromState = /*forwardVisitedStates[state]; */ backwardVisitedStates[state];
            if (fromState.zHash == 0) throw new InvalidOperationException($"Broken backward chain at state {state:X} after {backwardSteps.Count} steps");
            backwardSteps.Add(fromState);
            state = fromState.zHash;
        }
        return (forwardSteps, backwardSteps);
    }

    public void PrintSolution()
    {
        if (solutionIndicator.commonState == 0) return;

        var (forwardSteps, backwardSteps) = CollectSolutionSteps();
        var state = backwardSteps.Count > 0 ? backwardSteps[^1].zHash : solutionIndicator.commonState;

        var endIdx = endStateZs.IndexOf(state);
        var bckState = bckStates[endIdx];

        var sb = new StringBuilder();
        var playerPos = WriteSolutionMoves(sb, forwardSteps);
        WriteReversedSolutionMoves(sb, backwardSteps, playerPos, bckState);
        string solution = sb.ToString();


        int pushCount = forwardSteps.Count + backwardSteps.Count;
        Console.WriteLine($"{pushCount} (F/B:{forwardSteps.Count}/{backwardSteps.Count}) pushes, {solution.Length - pushCount} moves, " +
            $"deadlockrate: {fwdState.reachable._pulldeadlockCnt}/{fwdState.reachable._pullmoveCnt}" +
            $":{bckState.reachable._pulldeadlockCnt}/{bckState.reachable._pullmoveCnt}"
        );

        Console.WriteLine(solution);

        var error = SolutionVerifier.Verify(level, solution);
        Console.WriteLine(error == null ? "OK" : $"WRONG: {error}");

    }

    private int WriteSolutionMoves(StringBuilder sb, List<HashState> steps)
    {
        steps.Reverse();
        var playerPos = level.playerPosition;

        MoveStateInto(fwdState, startStateZ, forwardVisitedStates, false, new (100), new (100));

        foreach (var step in steps)
        {
            sb.Append(fwdState.FindPlayerPath(playerPos, step.move));
            sb.Append(Move.PushCodeForDirection[step.move.Direction]);
            fwdState.ApplyPushMove(step.move);
            // after a push the player stands where the box was
            // (reachable.playerPosition is the normalized/min position of the area, not the actual one)
            playerPos = step.move.BoxPos;
        }

        return playerPos;
    }

    private void WriteReversedSolutionMoves(StringBuilder sb, List<HashState> steps, int playerPos, State bckState)
    {
        // this shouldn't be necessary, the state is already in the commonState
        MoveStateInto(bckState, solutionIndicator.commonState, backwardVisitedStates /*forwardVisitedStates*/, true, new (100), new (100));

        foreach (var step in steps)
        {
            sb.Append(bckState.FindPlayerPath(playerPos, step.move));
            sb.Append(Move.PushCodeForDirection[step.move.Direction]);
            bckState.ApplyPushMove(step.move);
            playerPos = step.move.BoxPos;
        }
    }


    /* */


    protected class ForwardSolverThread(State fwdState, StatesToProcess statesToProcess, StateTable forwardVisitedStates, StateTableBack backwardVisitedStates, SolutionIndicator solution)
    {

        readonly DynamicList<HashState> sourceAncestors = new(100);
        readonly DynamicList<HashState> targetAncestors = new(100);
        readonly Move[] moves = new Move[fwdState.MaxMoves];   // reused for every expansion, no allocation
        readonly PICorralPruner piCorral = new(fwdState.Level);

        // The best child of the last expansion, kept for this thread instead of going through the queue (see the end of
        // SolveForwardOneStep). Expanding it next only needs a 1-step MoveStateInto, and saves an Enqueue + Dequeue.
        bool hasNext = false;
        ToProcess next;

        public long Expansions;     // states expanded by this thread

        public Move MoveStateInto2(State state, ulong targetZHash)
        {
            return MoveStateInto(state, targetZHash, forwardVisitedStates, false, sourceAncestors, targetAncestors) ?? (0, 0);
        }
        public void SolveForwardOneStep()
        {
            long t0 = 0;
            Prof.Start(ref t0);
            if (hasNext || statesToProcess.Count > 0)
            {
                ToProcess toProcess;
                if (hasNext)
                {
                    toProcess = next;
                    hasNext = false;
                }
                else
                {
                    toProcess = statesToProcess.Dequeue();
                }
                var pushes = toProcess.distance + 1;
                ulong stateZHash = toProcess.state;

                if (stateZHash == 0) { Prof.Lap(Prof.T.Idle, ref t0); return; }
                Prof.Lap(Prof.T.Dequeue, ref t0);
                Prof.Inc(Prof.C.Expansions);
                Expansions++;

                // the best child so far, held back from the queue
                bool holding = false;
                ToProcess held = default;
                int heldPriority = int.MaxValue;

                var lastMove = MoveStateInto2(fwdState, stateZHash);
                Prof.Lap(Prof.T.MoveStateInto, ref t0);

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
                    if (PICorralPruning) moveCount = piCorral.Prune(fwdState, moves, moveCount);
                }
                fwdState.SaveReachable();   // the parent's table is valid here, restore it after each child
                Prof.Lap(Prof.T.GenMoves, ref t0);

                // Console.WriteLine("Processing state...");
                // fullState.PrintTable();

                for (int i = 0; i < moveCount; i++)
                {
                    Move move = moves[i];
                    bool applied = fwdState.ApplyPushMove(move);
                    Prof.Lap(Prof.T.ApplyMove, ref t0);
                    if (applied)
                    {
                        Prof.Inc(Prof.C.Children);
                        var newZHash = fwdState.GetZHash();
                        Prof.Lap(Prof.T.ZHash, ref t0);

                        bool added = forwardVisitedStates.TryAdd(newZHash, (stateZHash, move));
                        Prof.Lap(Prof.T.VisitedTryAdd, ref t0);
                        if (added)
                        {
                            bool met = backwardVisitedStates.ContainsKey(newZHash);
                            Prof.Lap(Prof.T.OtherContains, ref t0);
                            if (met)
                            {
                                Interlocked.CompareExchange(ref solution.commonState, newZHash, 0);
                                return;
                            }

                            int pushDistance = fwdState.GetHeuristicPushDistance();
                            Prof.Lap(Prof.T.Heuristic, ref t0);
                            if (pushDistance < HeuristicDistances.Unreachable)
                            {
                                var item = new ToProcess { state = newZHash, distance = pushes + (move.IsSameBoxAsBefore ? 0 : PunishNotSameBox) };
                                int priority = pushDistance*HeuristicWeight + pushes + (move.IsSameBoxAsBefore ? 0 : PunishNotSameBox);

                                // hold back the best child, enqueue the rest
                                if (priority < heldPriority)
                                {
                                    if (holding) statesToProcess.Enqueue(held, heldPriority);
                                    held = item;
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

                // Expand the best child next, if nothing better is waiting in the queue (lowestPriority is a hint, it can
                // be a bit off, which only means we keep the child a bit less or more often). Otherwise it goes to the queue.
                if (holding)
                {
                    if (forced || heldPriority <= Volatile.Read(ref statesToProcess.lowestPriority) + HoldSlack || statesToProcess.Count == 0)
                    {
                        next = held;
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
            }
            else Prof.Lap(Prof.T.Idle, ref t0);
        }
    }

    protected class BackwardSolverThread(State[] bckStates, StatesToProcessBck statesToProcessBck, StateTable forwardVisitedStates, StateTableBack backwardVisitedStates, SolutionIndicator solution)
    {
        readonly DynamicList<HashState> sourceAncestors = new(100);
        readonly DynamicList<HashState> targetAncestors = new(100);
        readonly Move[] moves = new Move[bckStates[0].MaxMoves];   // reused for every expansion, no allocation
        readonly PICorralPruner piCorral = new(bckStates[0].Level);

        // The best child of the last expansion, kept for this thread instead of going through the queue (see the end of
        // SolveReverseOneStep). Expanding it next only needs a 1-step MoveStateInto, and saves an Enqueue + Dequeue.
        bool hasNext = false;
        ToProcessBck next;

        public long Expansions;     // states expanded by this thread

        public Move MoveStateInto2(State state, ulong targetZHash)
        {
            return MoveStateInto(state, targetZHash, backwardVisitedStates, true, sourceAncestors, targetAncestors) ?? (0, 0);
        }
        public void SolveReverseOneStep()
        {
            long t0 = 0;
            Prof.Start(ref t0);
            if (hasNext || statesToProcessBck.Count > 0)
            {
                ToProcessBck toProcess;
                if (hasNext)
                {
                    toProcess = next;
                    hasNext = false;
                }
                else
                {
                    toProcess = statesToProcessBck.Dequeue();
                }
                var pulls = toProcess.distance + 1;
                ulong stateZHash = toProcess.state;

                if (stateZHash == 0) { Prof.Lap(Prof.T.Idle, ref t0); return; }
                Prof.Lap(Prof.T.Dequeue, ref t0);
                Prof.Inc(Prof.C.Expansions);
                Expansions++;

                // the best child so far, held back from the queue
                bool holding = false;
                ToProcessBck held = default;
                int heldPriority = int.MaxValue;

                var bckState = bckStates[toProcess.bckStateIdx];
                var lastMove = MoveStateInto2(bckState, stateZHash);
                Prof.Lap(Prof.T.MoveStateInto, ref t0);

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

                for (int i = 0; i < moveCount; i++)
                {
                    Move move = moves[i];
                    bool applied = bckState.ApplyPullMove(move);
                    Prof.Lap(Prof.T.ApplyMove, ref t0);
                    if (applied)
                    {
                        Prof.Inc(Prof.C.Children);
                        var newZHash = bckState.GetZHash();
                        Prof.Lap(Prof.T.ZHash, ref t0);

                        // move.BackwardStateBit = true;
                        // the forward search wouldn't push this box from the new state (PI-corral): not needed as a predecessor
                        bool allowed = !PICorralPruningBackward || piCorral.Allows(bckState, move.BoxPos);
                        if (!allowed) Prof.Inc(Prof.C.PICorralBackwardPruned);
                        bool added = allowed && backwardVisitedStates.TryAdd(newZHash, (stateZHash, move));
                        Prof.Lap(Prof.T.VisitedTryAdd, ref t0);
                        if (added)
                        {
                            bool met = forwardVisitedStates.ContainsKey(newZHash);
                            Prof.Lap(Prof.T.OtherContains, ref t0);
                            if (met)
                            {
                                Interlocked.CompareExchange(ref solution.commonState, newZHash, 0);
                                return;
                            }
                            int pullDistance = bckState.GetHeuristicPullDistance();
                            Prof.Lap(Prof.T.Heuristic, ref t0);
                            if (pullDistance < HeuristicDistances.Unreachable)
                            {
                                var item = new ToProcessBck { state = newZHash, bckStateIdx = toProcess.bckStateIdx, distance = pulls + (move.IsSameBoxAsBefore ? 0 : PunishNotSameBox) };
                                int priority = pullDistance*HeuristicWeight + pulls + (move.IsSameBoxAsBefore ? 0 : PunishNotSameBox);

                                // hold back the best child, enqueue the rest
                                if (priority < heldPriority)
                                {
                                    if (holding) statesToProcessBck.Enqueue(held, heldPriority);
                                    held = item;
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

                // Expand the best child next, if nothing better is waiting in the queue (lowestPriority is a hint, it can
                // be a bit off, which only means we keep the child a bit less or more often). Otherwise it goes to the queue.
                if (holding)
                {
                    if (forced || heldPriority <= Volatile.Read(ref statesToProcessBck.lowestPriority) + HoldSlack || statesToProcessBck.Count == 0)
                    {
                        next = held;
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
            }
            else Prof.Lap(Prof.T.Idle, ref t0);
        }
    }

}       /// Solver

