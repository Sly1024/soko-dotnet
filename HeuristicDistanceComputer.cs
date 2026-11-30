using System;
using System.Numerics;
using soko.Collections;

namespace soko;

public class HeuristicDistanceComputer
{
    private readonly int numBoxes;

    public FastBitArray boxUsed;
    public FastBitArray goalUsed;

    private readonly Level level;

    public HeuristicDistanceComputer(Level level)
    {
        this.level = level;
        numBoxes = level.boxPositions.Length;

        boxUsed = new FastBitArray(numBoxes);
        goalUsed = new FastBitArray(numBoxes);

        if (numBoxes > 0xFFFF) throw new ArgumentException("Too many boxes for the packed sort keys");
        boxMask = new ulong[level.distances.MaskWords];
        sortKeys = new long[numBoxes * numBoxes];
    }

    // box positions as a bitmask over HeuristicDistances.CellIndex
    private readonly ulong[] boxMask;

    // packed (dist << 32 | box << 16 | goal) - sorting primitive longs is much faster than tuples with an IComparer
    private readonly long[] sortKeys;

    // Minimum perfect matching (Hungarian method) instead of the greedy matching: a much better lower bound, e.g.
    // orig_3: ~0.5-1M instead of 10.5M visited states. SOKO_HEURISTIC=greedy selects the old greedy matching.
    public static readonly bool UseHungarian = Environment.GetEnvironmentVariable("SOKO_HEURISTIC") != "greedy";

    public int GetHeuristicDistance(int[] boxPositions, PlayerReachable reachable, bool push)
    {
        return UseHungarian ? GetMinimumMatchingDistance(boxPositions, reachable, push) : GetGreedyDistance(boxPositions, reachable, push);
    }

    // ---- minimum perfect matching (Hungarian method) ----

    private const int BigCost = 1 << 22;    // "unreachable" in the cost matrix
    private int[,] cost;
    private int[] hu, hv, hp, hway, hminv;
    private bool[] hused;
    private int[] rowBox, colTarget;

    /// <summary>
    /// The minimum-cost perfect matching between the boxes that are not on a target and the free targets
    /// (cost = push distance + boxes on the path). Returns Unreachable if there is no perfect matching with finite costs:
    /// a "bipartite deadlock" - every box may reach some goal, but not all of them at the same time.
    /// </summary>
    public int GetMinimumMatchingDistance(int[] boxPositions, PlayerReachable reachable, bool push)
    {
        var hd = level.distances;
        var cellIndex = hd.CellIndex;
        var maskWords = hd.MaskWords;
        var distances = push ? hd.Pushes : hd.Pulls;
        var pathMasks = push ? hd.PushPathMasks : hd.PullPathMasks;
        var targets = push ? level.goalPositions : level.boxPositions;     // pulls go back to the initial box positions
        var rTable = reachable.table;
        var onTargetFlag = push ? Cell.Goal : Cell.Box;

        if (cost == null)
        {
            int n1 = numBoxes + 1;
            cost = new int[n1, n1];
            hu = new int[n1]; hv = new int[n1]; hp = new int[n1]; hway = new int[n1]; hminv = new int[n1];
            hused = new bool[n1];
            rowBox = new int[n1]; colTarget = new int[n1];
        }

        Array.Clear(boxMask);
        foreach (var boxPos in boxPositions)
        {
            var bit = cellIndex[boxPos];
            boxMask[bit >> 6] |= 1UL << (bit & 63);
        }

        int n = 0, m = 0;
        foreach (var boxPos in boxPositions) if (!level.table[boxPos].has(onTargetFlag)) rowBox[++n] = boxPos;
        for (int t = 0; t < numBoxes; t++) if (rTable[targets[t]] != PlayerReachable.BOX) colTarget[++m] = t;
        if (n == 0) return 0;
        if (n != m) return GetGreedyDistance(boxPositions, reachable, push);     // shouldn't happen

        for (int i = 1; i <= n; i++)
        {
            int boxPos = rowBox[i];
            var boxDistances = distances[boxPos];
            var pairMaskStart = boxPos * numBoxes * maskWords;
            for (int j = 1; j <= m; j++)
            {
                int t = colTarget[j];
                int d = boxDistances == null ? HeuristicDistances.Unreachable : boxDistances[t];
                if (d >= HeuristicDistances.Unreachable) { cost[i, j] = BigCost; continue; }
                var mk = pairMaskStart + t * maskWords;
                for (var w = 0; w < maskWords; w++) d += BitOperations.PopCount(pathMasks[mk + w] & boxMask[w]);
                cost[i, j] = d;
            }
        }

        // Hungarian method, O(n^3) (potentials u, v; p[j] = row matched to column j)
        for (int j = 0; j <= m; j++) { hv[j] = 0; hp[j] = 0; }
        for (int i = 0; i <= n; i++) hu[i] = 0;
        for (int i = 1; i <= n; i++)
        {
            hp[0] = i;
            int j0 = 0;
            for (int j = 0; j <= m; j++) { hminv[j] = int.MaxValue; hused[j] = false; }
            do
            {
                hused[j0] = true;
                int i0 = hp[j0], delta = int.MaxValue, j1 = 0;
                for (int j = 1; j <= m; j++)
                {
                    if (hused[j]) continue;
                    int cur = cost[i0, j] - hu[i0] - hv[j];
                    if (cur < hminv[j]) { hminv[j] = cur; hway[j] = j0; }
                    if (hminv[j] < delta) { delta = hminv[j]; j1 = j; }
                }
                for (int j = 0; j <= m; j++)
                {
                    if (hused[j]) { hu[hp[j]] += delta; hv[j] -= delta; }
                    else hminv[j] -= delta;
                }
                j0 = j1;
            } while (hp[j0] != 0);
            do { int j1 = hway[j0]; hp[j0] = hp[j1]; j0 = j1; } while (j0 != 0);
        }

        int total = 0;
        for (int j = 1; j <= m; j++)
        {
            int c = cost[hp[j], j];
            if (c >= BigCost) return HeuristicDistances.Unreachable;    // bipartite deadlock
            total += c;
        }
        return total;
    }

    // ---- greedy matching ----

    public int GetGreedyDistance(int[] boxPositions, PlayerReachable reachable, bool push)
    {
        var hd = level.distances;
        var cellIndex = hd.CellIndex;
        var maskWords = hd.MaskWords;
        var distances = push ? hd.Pushes : hd.Pulls;
        var pathMasks = push ? hd.PushPathMasks : hd.PullPathMasks;
        var rTable = reachable.table;
        var boxOnGoalFlag = push ? Cell.Goal : Cell.Box;

        // build the box bitmask
        Array.Clear(boxMask);
        foreach (var boxPos in boxPositions)
        {
            var bit = cellIndex[boxPos];
            boxMask[bit >> 6] |= 1UL << (bit & 63);
        }

        int numKeys = 0;
        int numBoxesAdded = 0;

        for (int boxIdx = 0; boxIdx < boxPositions.Length; boxIdx++)
        {
            int boxPos = boxPositions[boxIdx];
            if (level.table[boxPos].has(boxOnGoalFlag)) continue; // if box is on Goal, its distance = 0, skip

            var boxDistances = distances[boxPos];
            var pairMaskStart = boxPos * numBoxes * maskWords;

            for (var goalIdx = 0; goalIdx < numBoxes; goalIdx++)
            {
                if (rTable[level.goalPositions[goalIdx]] == PlayerReachable.BOX) continue;   // goal has a box on it, skip

                var distance = boxDistances[goalIdx];
                if (distance == HeuristicDistances.Unreachable) continue;    // unreachable goal, skip

                // +1 for each box on the "optimal" path from the box to the goal
                var m = pairMaskStart + goalIdx * maskWords;
                for (var i = 0; i < maskWords; i++)
                {
                    distance += BitOperations.PopCount(pathMasks[m + i] & boxMask[i]);
                }

                sortKeys[numKeys++] = ((long)distance << 32) | ((long)boxIdx << 16) | (long)goalIdx;
            }
            numBoxesAdded++;
        }
        Array.Sort(sortKeys, 0, numKeys);

        boxUsed.Clear();
        goalUsed.Clear();

        int sumDistance = 0;

        for (var i = 0; i < numKeys; i++)
        {
            var key = sortKeys[i];
            int box = (int)(key >> 16) & 0xFFFF;
            int goal = (int)key & 0xFFFF;
            if (!boxUsed[box] && !goalUsed[goal])
            {
                boxUsed[box] = true;
                goalUsed[goal] = true;
                sumDistance += (int)(key >> 32);
                if (--numBoxesAdded == 0) break;
            }
        }

        return sumDistance;
    }

    /** basic greedy algo **/

    // public int GetHeuristicDistance(int[] boxPositions, bool push)
    // {
    //     distArr.Clear();
    //     int numBoxesAdded = 0;
    //     var pushes = push ? level.distances.Pushes : level.distances.Pulls;

    //     for (int boxIdx = 0; boxIdx < boxPositions.Length; boxIdx++)
    //     {
    //         int boxPos = boxPositions[boxIdx];
    //         if (level.table[boxPos].has(push ? Cell.Goal : Cell.Box)) continue;

    //         var distances = pushes[boxPos];
    //         for (var goalIdx = 0; goalIdx < numBoxes; goalIdx++)
    //         {
    //             distArr.Add((boxIdx, goalIdx, distances[goalIdx]));
    //         }
    //         numBoxesAdded++;
    //     }
    //     Array.Sort(distArr.items, 0, distArr.idx, bgdComparer);

    //     boxUsed.Clear();
    //     goalUsed.Clear();

    //     int sumDistance = 0;

    //     for (var i = 0; i < distArr.idx; i++)
    //     {
    //         var (box, goal, dist) = distArr.items[i];
    //         if (!boxUsed[box] && !goalUsed[goal])
    //         {
    //             boxUsed[box] = true;
    //             goalUsed[goal] = true;
    //             sumDistance += dist;
    //             if (--numBoxesAdded == 0) break;
    //         }
    //     }

    //     return sumDistance;
    // }
}