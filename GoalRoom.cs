using System;
using System.Text;

namespace soko;

/// <summary>
/// A goal room: an area that contains all the goals, and is connected to the rest of the level through a single
/// cell, the choke point. Boxes enter the room by being pushed through the choke point (see the README: Goal room packing).
///
///     outside  E  C  room          E = entry cell (ChokePoint - DirOffset[Direction])
///          @$ ->  -> ...           C = choke point, boxes are pushed from E onto C, then from C into the room
///
/// Detection (O(cells^2), the levels are small): for every candidate cell C, treat it as a wall and flood-fill from
/// one goal; that area is the room. C is valid if the room contains all goals, no initial box, not the player, and a box
/// can be pushed through C into the room: C is a tunnel cell along some direction d (walls on both sides), C+d is in the
/// room, C-d and C-2d are outside floor cells.
/// The smallest valid room wins ("closest to the goals"). If there is none, the level has no single goal room.
/// </summary>
public class GoalRoom
{
    public int ChokePoint;
    /// <summary>The push direction (index into Level.DirOffset) from the entry cell, through the choke point, into the room</summary>
    public int Direction;
    public int EntryCell;
    /// <summary>[pos] = the cell is inside the room (the choke point is not)</summary>
    public bool[] InRoom;
    public int Size;

    public static GoalRoom Detect(Level level)
    {
        var table = level.table;
        int len = table.Length;
        if (level.goalPositions.Length == 0) return null;

        var visited = new bool[len];
        var stack = new int[len];
        GoalRoom best = null;

        for (int c = 0; c < len; c++)
        {
            var cell = table[c];
            if (cell.has(Cell.Wall) || cell.has(Cell.Goal) || cell.has(Cell.Box) || c == level.playerPosition) continue;

            // flood-fill from the first goal, with C blocked
            Array.Clear(visited);
            int size = FillFrom(level, level.goalPositions[0], c, visited, stack);

            if (best != null && size >= best.Size) continue;    // we're looking for the smallest room
            if (!IsValidRoom(level, visited)) continue;

            int dir = FindEntryDirection(level, c, visited);
            if (dir < 0) continue;

            best = new GoalRoom
            {
                ChokePoint = c,
                Direction = dir,
                EntryCell = c - Level.DirOffset[dir],
                InRoom = (bool[])visited.Clone(),
                Size = size,
            };
        }
        return best;
    }

    private static int FillFrom(Level level, int start, int blocked, bool[] visited, int[] stack)
    {
        var table = level.table;
        int w = level.width;
        int sp = 0, size = 0;
        visited[start] = true;
        stack[sp++] = start;
        while (sp > 0)
        {
            int pos = stack[--sp];
            size++;
            foreach (var n in (ReadOnlySpan<int>)[pos - 1, pos + 1, pos - w, pos + w])
            {
                if (n == blocked || visited[n] || table[n].has(Cell.Wall)) continue;
                visited[n] = true;
                stack[sp++] = n;
            }
        }
        return size;
    }

    // all goals inside, no initial box, no player
    private static bool IsValidRoom(Level level, bool[] inRoom)
    {
        foreach (var g in level.goalPositions) if (!inRoom[g]) return false;
        foreach (var b in level.boxPositions) if (inRoom[b]) return false;
        return !inRoom[level.playerPosition];
    }

    // a direction d: C is a tunnel cell along d (walls on both sides), C+d is in the room, C-d (entry cell) and C-2d
    // (where the player pushes from) are floor outside the room.
    // The tunnel requirement makes the entry unambiguous: the box can only go straight through C, and after pushing it
    // onto C the player stands on the entry cell, exactly where it needs to be for the push into the room.
    // (A choke point with diagonal walls could have several push directions - not supported for now.)
    private static int FindEntryDirection(Level level, int c, bool[] inRoom)
    {
        var table = level.table;
        for (int dir = 0; dir < 4; dir++)
        {
            if (!level.IsTunnel(c, dir)) continue;
            int off = Level.DirOffset[dir];
            int inside = c + off, entry = c - off;
            if (!inRoom[inside] || table[entry].has(Cell.Wall) || inRoom[entry]) continue;
            int behind = entry - off;
            if (table[behind].has(Cell.Wall) || inRoom[behind]) continue;
            return dir;
        }
        return -1;
    }

    private static readonly string[] DirNames = ["left", "right", "up", "down"];

    public string Describe(Level level) =>
        $"choke point ({ChokePoint % level.width},{ChokePoint / level.width}), push {DirNames[Direction]} into the room, room size {Size} cells, {level.goalPositions.Length} goals";

    /// <summary>
    /// The level with the room marked: '#' wall, '$' box, '@' player, '.' goal (inside the room), ',' other room cells,
    /// 'C' choke point, 'E' entry cell, ' ' outside floor.
    /// </summary>
    public string Draw(Level level)
    {
        var sb = new StringBuilder();
        var table = level.table;
        for (int i = 0; i < table.Length; i++)
        {
            var cell = table[i];
            char ch =
                i == ChokePoint ? 'C' :
                i == EntryCell ? 'E' :
                i == level.playerPosition ? '@' :
                cell.has(Cell.Wall) ? '#' :
                cell.has(Cell.Box) ? (cell.has(Cell.Goal) ? '*' : '$') :
                cell.has(Cell.Goal) ? '.' :
                InRoom[i] ? ',' : ' ';
            sb.Append(ch);
            if (i % level.width == level.width - 1) sb.Append('\n');
        }
        return sb.ToString();
    }
}
