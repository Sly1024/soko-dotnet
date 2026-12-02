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

    // Minimum perfect matching (LAPJV) instead of the greedy matching: a much better lower bound, e.g.
    // orig_3: ~0.5-1M instead of 10.5M visited states. SOKO_HEURISTIC=greedy selects the old greedy matching.
    public static readonly bool UseHungarian = Environment.GetEnvironmentVariable("SOKO_HEURISTIC") != "greedy";

    public int GetHeuristicDistance(int[] boxPositions, PlayerReachable reachable, bool push)
    {
        return UseHungarian ? GetMinimumMatchingDistance(boxPositions, reachable, push) : GetGreedyDistance(boxPositions, reachable, push);
    }

    // ---- minimum perfect matching (Hungarian method) ----

    private const int BigCost = 1 << 22;    // "unreachable" in the cost matrix
    private int[] cost;                     // flat [row * stride + col], rows/cols 1-based (0 is used by the Hungarian method)
    private int stride;
    private int[] rowBox, colTarget, rowMinCol, colStamp;
    private int colStampValue;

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
            stride = numBoxes + 1;
            cost = new int[stride * stride];
            jvRowsol = new int[stride]; jvColsol = new int[stride]; jvV = new int[stride]; jvFree = new int[stride]; jvMatches = new int[stride];
            jvD = new int[stride]; jvPred = new int[stride]; jvCollist = new int[stride];
            assignCol = new int[stride];
            rowBox = new int[stride]; colTarget = new int[stride]; rowMinCol = new int[stride]; colStamp = new int[stride];
        }

        Array.Clear(boxMask);
        foreach (var boxPos in boxPositions)
        {
            var bit = cellIndex[boxPos];
            boxMask[bit >> 6] |= 1UL << (bit & 63);
        }

        int n = 0, m = 0;
        // only boxes that are not on a target
        foreach (var boxPos in boxPositions) if (!level.table[boxPos].has(onTargetFlag)) rowBox[++n] = boxPos;
        // only targets that are not occupied by a box
        for (int t = 0; t < numBoxes; t++) if (rTable[targets[t]] != PlayerReachable.BOX) colTarget[++m] = t;
        if (n == 0) return 0;
        if (n != m) return GetGreedyDistance(boxPositions, reachable, push);     // shouldn't happen

        // cost matrix, and each row's cheapest column
        int sumRowMin = 0;
        for (int i = 1; i <= n; i++)
        {
            int boxPos = rowBox[i];
            var boxDistances = distances[boxPos];
            var pairMaskStart = boxPos * numBoxes * maskWords;
            int rowBase = i * stride;
            int min = BigCost, minCol = 0;
            for (int j = 1; j <= m; j++)
            {
                int t = colTarget[j];
                int d = boxDistances == null ? HeuristicDistances.Unreachable : boxDistances[t];
                if (d >= HeuristicDistances.Unreachable) { cost[rowBase + j] = BigCost; continue; }
                var mk = pairMaskStart + t * maskWords;
                for (var w = 0; w < maskWords; w++) d += BitOperations.PopCount(pathMasks[mk + w] & boxMask[w]);
                cost[rowBase + j] = d;
                if (d < min) { min = d; minCol = j; }
            }
            if (min >= BigCost) return HeuristicDistances.Unreachable;      // this box can't reach any free target
            rowMinCol[i] = minCol;
            sumRowMin += min;
        }

        // Fast paths. The sum of the row minima is a lower bound of every perfect matching, so if every row's cheapest
        // column is a different one, that assignment is optimal and we don't need the Hungarian method.
        if (n == 1) { Prof.Inc(Prof.C.MatchingFastPath); return sumRowMin; }
        if (++colStampValue == int.MaxValue) { Array.Clear(colStamp); colStampValue = 1; }
        bool distinct = true;
        for (int i = 1; i <= n; i++)
        {
            int col = rowMinCol[i];
            if (colStamp[col] == colStampValue) { distinct = false; break; }
            colStamp[col] = colStampValue;
        }
        if (distinct)
        {
            Prof.Inc(Prof.C.MatchingFastPath);
            return push && UseLinearConflicts ? sumRowMin + LinearConflicts(n, rowMinCol, distances) : sumRowMin;
        }
        Prof.Inc(Prof.C.MatchingFull);

        int result = Lapjv(n);
        if (push && UseLinearConflicts && result < HeuristicDistances.Unreachable)
        {
            for (int i = 0; i < n; i++) assignCol[i + 1] = jvRowsol[i] + 1;
            result += LinearConflicts(n, assignCol, distances);
        }
        return result;
    }

    // Linear conflicts (+2 for a pair of neighbouring boxes that must step aside), forward search only. Deterministic runs:
    // orig_43 -23% expansions, orig_2 -30%, autosoko_15 -26%, reddit01 +83%, the rest ~unchanged. Normal mode: orig_43
    // 1.4-2.0s instead of 2.9-3.5s. SOKO_NO_LINEAR_CONFLICTS turns them off.
    public static readonly bool UseLinearConflicts = Environment.GetEnvironmentVariable("SOKO_NO_LINEAR_CONFLICTS") == null;

    private int[] assignCol, rowAtPos, rowStampAt, usedStamp;
    private int lcStamp;

    /// <summary>
    /// Linear conflicts (forward search only): two boxes that are neighbours along an axis can't be pushed along that axis
    /// at all (towards each other is blocked, away needs the player on the other box), only perpendicular. If neither of
    /// them has a perpendicular push that brings it 1 closer to its assigned goal, one of them has to step aside and come
    /// back: at least 2 extra pushes. Each box is counted in at most one pair (3 in a row still cost only +2).
    /// assign[row] = the column (1-based) the row is matched to.
    /// </summary>
    private int LinearConflicts(int n, int[] assign, int[][] distances)
    {
        int len = level.table.Length, w = level.width;
        rowAtPos ??= new int[len];
        rowStampAt ??= new int[len];
        usedStamp ??= new int[numBoxes + 1];
        if (++lcStamp == int.MaxValue) { Array.Clear(rowStampAt); Array.Clear(usedStamp); lcStamp = 1; }

        for (int i = 1; i <= n; i++) { rowAtPos[rowBox[i]] = i; rowStampAt[rowBox[i]] = lcStamp; }

        int penalty = 0;
        for (int i = 1; i <= n; i++)
        {
            if (usedStamp[i] == lcStamp) continue;
            int b = rowBox[i];
            foreach (var axis in (ReadOnlySpan<int>)[1, w])
            {
                int nb = b + axis;
                if (rowStampAt[nb] != lcStamp) continue;
                int k = rowAtPos[nb];
                if (usedStamp[k] == lcStamp) continue;
                int perp = axis == 1 ? w : 1;
                if (!CanImprove(b, colTarget[assign[i]], perp, distances) && !CanImprove(nb, colTarget[assign[k]], perp, distances))
                {
                    penalty += 2;
                    usedStamp[i] = usedStamp[k] = lcStamp;
                    Prof.Inc(Prof.C.LinearConflict);
                    break;
                }
            }
        }
        return penalty;
    }

    // a push of the box perpendicular to the axis (either way) that has room and brings it 1 closer to the target
    private bool CanImprove(int pos, int target, int perp, int[][] distances)
    {
        int d0 = distances[pos][target];
        foreach (var step in (ReadOnlySpan<int>)[perp, -perp])
        {
            int to = pos + step, from = pos - step;
            if (level.table[to].has(Cell.Wall) || level.table[from].has(Cell.Wall)) continue;
            var dt = distances[to];
            if (dt != null && dt[target] == d0 - 1) return true;
        }
        return false;
    }

    private int[] jvRowsol, jvColsol, jvV, jvFree, jvMatches, jvD, jvPred, jvCollist;

    // Jonker-Volgenant (LAPJV) on the n x n matrix at cost[(i+1) * stride + (j+1)], 0-based i, j.
    // Column reduction, reduction transfer and two passes of augmenting row reduction assign most rows cheaply, only the
    // remaining free rows need a shortest augmenting path. Same result as the Hungarian method, 2-4x faster here.
    private int Lapjv(int n)
    {
        const int BIG = int.MaxValue / 4;
        var c = cost; int sw = stride;
        var rowsol = jvRowsol; var colsol = jvColsol; var v = jvV; var free = jvFree; var matches = jvMatches;
        var d = jvD; var pred = jvPred; var collist = jvCollist;
        int C(int i, int j) => c[(i + 1) * sw + j + 1];

        for (int i = 0; i < n; i++) matches[i] = 0;
        // column reduction
        for (int j = n - 1; j >= 0; j--)
        {
            int min = C(0, j), imin = 0;
            for (int i = 1; i < n; i++) if (C(i, j) < min) { min = C(i, j); imin = i; }
            v[j] = min;
            if (++matches[imin] == 1) { rowsol[imin] = j; colsol[j] = imin; }
            else if (v[j] < v[rowsol[imin]]) { int j1 = rowsol[imin]; rowsol[imin] = j; colsol[j] = imin; colsol[j1] = -1; }
            else colsol[j] = -1;
        }
        // reduction transfer
        int numfree = 0;
        for (int i = 0; i < n; i++)
        {
            if (matches[i] == 0) free[numfree++] = i;
            else if (matches[i] == 1)
            {
                int j1 = rowsol[i], min = BIG;
                for (int j = 0; j < n; j++) if (j != j1 && C(i, j) - v[j] < min) min = C(i, j) - v[j];
                v[j1] -= min;
            }
        }
        // augmenting row reduction (2 passes)
        for (int loop = 0; loop < 2; loop++)
        {
            int k = 0, prvnumfree = numfree;
            numfree = 0;
            while (k < prvnumfree)
            {
                int i = free[k++];
                int umin = C(i, 0) - v[0], j1 = 0, j2 = 0, usubmin = BIG;
                for (int j = 1; j < n; j++)
                {
                    int h = C(i, j) - v[j];
                    if (h < usubmin)
                    {
                        if (h >= umin) { usubmin = h; j2 = j; }
                        else { usubmin = umin; umin = h; j2 = j1; j1 = j; }
                    }
                }
                int i0 = colsol[j1];
                if (umin < usubmin) v[j1] -= usubmin - umin;
                else if (i0 >= 0) { j1 = j2; i0 = colsol[j2]; }
                rowsol[i] = j1; colsol[j1] = i;
                if (i0 >= 0)
                {
                    if (umin < usubmin) free[--k] = i0;
                    else free[numfree++] = i0;
                }
            }
        }
        // augment the remaining free rows (shortest augmenting paths)
        if (numfree > 0) { Prof.Inc(Prof.C.LapjvAugmented); Prof.Inc(Prof.C.LapjvAugmentedRows, numfree); }
        for (int f = 0; f < numfree; f++)
        {
            int freerow = free[f];
            for (int j = 0; j < n; j++) { d[j] = C(freerow, j) - v[j]; pred[j] = freerow; collist[j] = j; }
            int low = 0, up = 0, last = 0, endofpath = 0, min = 0;
            bool unassignedfound = false;
            do
            {
                if (up == low)
                {
                    last = low - 1;
                    min = d[collist[up++]];
                    for (int k = up; k < n; k++)
                    {
                        int j = collist[k], h = d[j];
                        if (h <= min)
                        {
                            if (h < min) { up = low; min = h; }
                            collist[k] = collist[up]; collist[up++] = j;
                        }
                    }
                    for (int k = low; k < up; k++)
                        if (colsol[collist[k]] < 0) { endofpath = collist[k]; unassignedfound = true; break; }
                }
                if (!unassignedfound)
                {
                    int j1 = collist[low++];
                    int i = colsol[j1];
                    int h = C(i, j1) - v[j1] - min;
                    for (int k = up; k < n; k++)
                    {
                        int j = collist[k];
                        int v2 = C(i, j) - v[j] - h;
                        if (v2 < d[j])
                        {
                            pred[j] = i;
                            if (v2 == min)
                            {
                                if (colsol[j] < 0) { endofpath = j; unassignedfound = true; break; }
                                collist[k] = collist[up]; collist[up++] = j;
                            }
                            d[j] = v2;
                        }
                    }
                }
            } while (!unassignedfound);
            for (int k = 0; k <= last; k++) { int j1 = collist[k]; v[j1] += d[j1] - min; }
            int ii;
            do
            {
                ii = pred[endofpath];
                colsol[endofpath] = ii;
                int j1 = endofpath; endofpath = rowsol[ii]; rowsol[ii] = j1;
            } while (ii != freerow);
        }

        int total = 0;
        for (int i = 0; i < n; i++)
        {
            int cc = C(i, rowsol[i]);
            if (cc >= BigCost) return HeuristicDistances.Unreachable;
            total += cc;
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