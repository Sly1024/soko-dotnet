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

    public int GetHeuristicDistance(int[] boxPositions, PlayerReachable reachable, bool push)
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