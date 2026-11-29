using System.Collections.Generic;

namespace soko;

public class HeuristicDistances
{
    private readonly Level level;

    // [currentBoxPosition][goalIndex] = distance
    public int[][] Pushes;

    // [currentBoxPosition][initialBoxPositionIndex] = distance
    public int[][] Pulls;

    public int numBoxes;

    // This is a value that indicates the cell is unreachable by pushes or pulls
    // It has to be > T*numBoxes - where T is the max push/pull distance, 
    // proportional to the TableSize (hence T). The following numbers are just assumptions:
    // since the table size is less than 128x128/2 = 8K, the numBoxes < 512,
    // I assume it's OK if Unreachable > 8K * 512, that leaves room for 
    // adding 512 (numBoxes) pieces of Unreachable without running out of int.MaxValue
    public const int Unreachable = 1 << 22;

    public HeuristicDistances(Level level)
    {
        this.level = level;
        numBoxes = level.boxPositions.Length;

        Pushes = new int[level.table.Length][];
        Pulls = new int[level.table.Length][];

        for (var i = 0; i < numBoxes; i++) {
            TryPullMoves(level.goalPositions[i], i);
        }

        for (var i = 0; i < numBoxes; i++) {
            TryPushMoves(level.boxPositions[i], i);
        }

        BuildCellIndex();
        PushPathMasks = BuildPathMasks(Pushes);
        PullPathMasks = BuildPathMasks(Pulls);
    }

    /*
     * Path masks: for every (box position, goal index) pair we precompute the cells of the "optimal" path
     * (following the decreasing distances) as a bitmask. Then the "boxes on the path" penalty in the heuristic
     * is just PopCount(pathMask & boxMask) instead of walking the path cell by cell.
     *
     * The bits are indexed by CellIndex[pos] (only non-wall cells get an index) to keep the masks small.
     * The start cell (the box itself) is NOT part of the path, the goal cell is.
     */

    // [pos] = compact index of a non-wall cell, -1 for walls
    public int[] CellIndex;
    // number of ulongs in one path mask
    public int MaskWords;

    // [(pos * numBoxes + goalIdx) * MaskWords + word], all zeros for unreachable pairs
    public ulong[] PushPathMasks;
    public ulong[] PullPathMasks;

    private void BuildCellIndex()
    {
        CellIndex = new int[level.table.Length];
        int n = 0;
        for (var pos = 0; pos < CellIndex.Length; pos++)
        {
            CellIndex[pos] = level.table[pos].has(Cell.Wall) ? -1 : n++;
        }
        MaskWords = (n + 63) / 64;
    }

    private ulong[] BuildPathMasks(int[][] distances)
    {
        var w = level.width;
        var masks = new ulong[level.table.Length * numBoxes * MaskWords];

        for (var startPos = 0; startPos < distances.Length; startPos++)
        {
            if (distances[startPos] == null) continue;

            for (var goalIdx = 0; goalIdx < numBoxes; goalIdx++)
            {
                var currentPos = startPos;
                var currentDistance = distances[currentPos][goalIdx];
                if (currentDistance == Unreachable) continue;

                var maskStart = (startPos * numBoxes + goalIdx) * MaskWords;

                // same walk as the original heuristic: step to the neighbour with the smallest distance
                // (ties are resolved in the -1, +1, -w, +w order)
                while (currentDistance > 0)
                {
                    var nextPos = currentPos;
                    if (distances[currentPos - 1] != null && distances[currentPos - 1][goalIdx] < currentDistance) currentDistance = distances[nextPos = currentPos - 1][goalIdx];
                    if (distances[currentPos + 1] != null && distances[currentPos + 1][goalIdx] < currentDistance) currentDistance = distances[nextPos = currentPos + 1][goalIdx];
                    if (distances[currentPos - w] != null && distances[currentPos - w][goalIdx] < currentDistance) currentDistance = distances[nextPos = currentPos - w][goalIdx];
                    if (distances[currentPos + w] != null && distances[currentPos + w][goalIdx] < currentDistance) currentDistance = distances[nextPos = currentPos + w][goalIdx];

                    if (currentPos == nextPos) throw new System.ArgumentException("HeuristicDistances error - no path found to goal");

                    var bit = CellIndex[nextPos];
                    masks[maskStart + (bit >> 6)] |= 1UL << (bit & 63);
                    currentPos = nextPos;
                }
            }
        }

        return masks;
    }

    private void TryPullMoves(int pos, int goalIndex)
    {
        var stack = new Stack<int>();
        
        SetDistance(Pushes, pos, goalIndex, 0);
        stack.Push(pos);

        while (stack.Count > 0) {
            pos = stack.Pop();
            var dist = GetDistance(Pushes, pos, goalIndex) + 1;

            for (var dir = 0; dir < 4; dir++) {
                var offset = Level.DirOffset[dir];
                var newPos = pos + offset;
                if (!level.table[newPos].has(Cell.Wall) && !level.table[newPos + offset].has(Cell.Wall)) {
                    if (dist < GetDistance(Pushes, newPos, goalIndex)) {
                        SetDistance(Pushes, newPos, goalIndex, dist);
                        stack.Push(newPos);
                    }
                }
            }
        }
    }

    private void TryPushMoves(int pos, int boxIndex)
    {
        var stack = new Stack<int>();
        
        SetDistance(Pulls, pos, boxIndex, 0);
        stack.Push(pos);

        while (stack.Count > 0) {
            pos = stack.Pop();
            var dist = GetDistance(Pulls, pos, boxIndex) + 1;

            for (var dir = 0; dir < 4; dir++) {
                var offset = Level.DirOffset[dir];
                var newPos = pos + offset;
                if (!level.table[newPos].has(Cell.Wall) && !level.table[pos - offset].has(Cell.Wall)) {
                    if (dist < GetDistance(Pulls, newPos, boxIndex)) {
                        SetDistance(Pulls, newPos, boxIndex, dist);
                        stack.Push(newPos);
                    }
                }
            }
        }
    }

    private static int GetDistance(int[][] distances, int pos, int index)
    {
        return distances[pos] == null ? Unreachable : distances[pos][index];
    }

    private void SetDistance(int[][] distances, int pos, int index, int distance)
    {
        (distances[pos] ??= GenerateDistanceArray())[index] = distance;
    }

    private int[] GenerateDistanceArray()
    {
        var arr = new int[numBoxes];
        for (var i = 0; i < arr.Length; i++) arr[i] = Unreachable;
        return arr;
    }

}
