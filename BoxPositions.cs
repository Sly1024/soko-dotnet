namespace soko;

public class BoxPositions
{
    readonly int numBoxes;

    // list and index are the inverse of each other: list[x] == y <-> index[y] == x
    public int[] list;
    readonly int[] index;

    public BoxPositions(int tableSize, int[] initialPositions)
    {
        numBoxes = initialPositions.Length;
        list = new int[numBoxes];
        index = new int[tableSize];

        int freeIdx = 0;
        foreach (var boxPos in initialPositions)
        {
            list[freeIdx] = boxPos;
            index[boxPos] = freeIdx;
            freeIdx++;
        }
    }

    public void Move(int oldPos, int newPos)
    {
        var idx = index[oldPos];
        list[idx] = newPos;
        index[newPos] = idx;
    }

    /// <summary>Replaces all positions (same number of boxes), e.g. when a state is loaded from its packed form.</summary>
    public void Set(System.ReadOnlySpan<int> positions)
    {
        for (int i = 0; i < numBoxes; i++)
        {
            list[i] = positions[i];
            index[positions[i]] = i;
        }
    }

    /// <summary>Sorts the list by cell index (the canonical order: it decides the order of the generated moves).</summary>
    public void Sort()
    {
        System.Array.Sort(list);
        for (int i = 0; i < numBoxes; i++) index[list[i]] = i;
    }

    public int[] ToArray()
    {
        return [.. list];
    }
}
