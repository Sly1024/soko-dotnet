using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;

namespace soko;

/*
 * Goal room packing (see README Phase 9).
 *
 * If the level has a single goal room with a tunnel choke point C (see GoalRoom), the problem is split in two:
 *
 * 1. Room phase (PlanRoom): solve the room alone. The player starts at the entry cell E, everything outside the room is a
 *    wall, and a new box can "spawn" at C when C is free and the player can reach E (in the real level: the next box
 *    has just been pushed onto C from E). It's a small search (the room has at most a few dozen cells), so it uses its own
 *    single-threaded A* with a bitmask state. The result is a packing plan: for the k-th box, the pushes inside the room
 *    between its spawn and the next spawn.
 *
 * 2. Main phase (BuildMainLevel + the normal solver): the room is replaced by walls, and behind C we add a straight,
 *    1-wide virtual corridor of N goal cells (N = number of boxes), padding the table if it doesn't fit. Every box has to
 *    be pushed through C into the corridor, so this is a plain Sokoban level and the whole solver works unchanged.
 *
 * 3. Combine: walk through the main phase's pushes, drop the ones inside the virtual corridor (they don't exist), and
 *    after the k-th push onto C insert the k-th segment of the room plan. Then the walking moves are computed on the real
 *    level, and the result is verified.
 *
 * Why the combined solution is valid: after a box is pushed onto C the player stands on E, exactly where the room plan
 * expects it. The room plan only uses room cells, C and E, which are the same in the real level. The main phase never
 * touches the room, and when it continues, C is free (the plan pushes every spawned box off C before the next spawn) and
 * the player can walk out of the room (the next spawn requires E to be reachable). The player's reachable area in the
 * real level is a superset of what each phase assumed, so every push stays legal.
 *
 * If anything fails (no plan, the corridor doesn't fit, the main phase has no solution), the caller falls back to the
 * normal solver.
 */
public static class GoalRoomPacking
{
    public const int MaxRoomStates = 3_000_000;

    /// <returns>the solution (moves string) for the original level, or null to fall back to the normal solver</returns>
    public static string Solve(Level level, Func<Level, Solver> runSolver)
    {
        var room = level.goalRoom;
        int w = level.width;
        int[] off = [-1, 1, -w, w];     // Level.DirOffset is static and gets overwritten by the next Level, keep our own

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var plan = PlanRoom(level, room, off, out string why);
        Console.WriteLine($"Goal room: room phase took {sw.Elapsed}");
        if (plan == null)
        {
            Console.WriteLine($"Goal room: no packing plan ({why})");
            return null;
        }
        Console.WriteLine($"Goal room: packing plan found, {plan.Sum(s => s.Count)} pushes inside the room");

        var main = BuildMainLevel(level, room, out why);
        if (main == null)
        {
            Console.WriteLine($"Goal room: can't build the main level ({why})");
            return null;
        }
        Console.WriteLine("Goal room: main level (room replaced by a virtual corridor):");
        Console.Write(main.text);

        var solver = runSolver(main.level);
        var pushes = solver?.GetSolutionPushes();
        if (pushes == null)
        {
            Console.WriteLine("Goal room: the main phase has no solution");
            return null;
        }

        var combined = Combine(main, pushes, plan, out why);
        if (combined == null)
        {
            Console.WriteLine($"Goal room: can't combine the phases ({why})");
            return null;
        }
        Console.WriteLine($"Goal room: main phase {pushes.Count} pushes (incl. virtual corridor), combined {combined.Count} pushes");

        var solution = PushesToMoves(level, off, combined, out why);
        if (solution == null) Console.WriteLine($"Goal room: can't replay the combined pushes ({why})");
        return solution;
    }

    // ------------------------------------------------------------------------------------------------ room phase

    // a node of the room search: boxes as a bitmask over the room-local cell indexes, plus the player's area
    private struct Node
    {
        public ulong boxes;
        public int player;      // normalized player position (minimum cell index of the player's area)
        public int g;           // pushes + spawns so far
        public int parent;
        public int eventBox;    // -1 = spawn, otherwise the pushed box's position (global index)
        public int eventDir;
    }

    /// <returns>for each spawned box (in order), the pushes (box position before the push, direction) until the next spawn</returns>
    public static List<List<(int box, int dir)>> PlanRoom(Level level, GoalRoom room, int[] off, out string why)
    {
        int len = level.table.Length;
        int c = room.ChokePoint, e = room.EntryCell;
        int n = level.goalPositions.Length;

        // room-local indexes of the cells a box can be on: the room cells and the choke point
        var local = new int[len];
        Array.Fill(local, -1);
        var cells = new List<int>();
        for (int i = 0; i < len; i++) if (room.InRoom[i]) { local[i] = cells.Count; cells.Add(i); }
        local[c] = cells.Count; cells.Add(c);
        if (cells.Count > 64) { why = $"room too big for the bitmask ({cells.Count} cells)"; return null; }

        bool IsBoxCell(int pos) => local[pos] >= 0;
        bool IsPlayerCell(int pos) => local[pos] >= 0 || pos == e;
        bool HasBox(ulong boxes, int pos) => local[pos] >= 0 && ((boxes >> local[pos]) & 1) != 0;

        ulong goalMask = 0;
        foreach (var g in level.goalPositions) goalMask |= 1UL << local[g];
        ulong cBit = 1UL << local[c];

        // pushes from each cell to the nearest goal (the solver's precomputed distances are valid inside the room too)
        var minDist = new int[len];
        foreach (var pos in cells)
        {
            var d = level.distances.Pushes[pos];
            minDist[pos] = d == null ? HeuristicDistances.Unreachable : d.Min();
        }
        if (minDist[c] >= HeuristicDistances.Unreachable) { why = "no goal reachable from the choke point"; return null; }

        int Heuristic(ulong boxes)
        {
            int h = 0, count = 0;
            for (ulong b = boxes; b != 0; b &= b - 1)
            {
                int pos = cells[BitOperations.TrailingZeroCount(b)];
                count++;
                if ((goalMask >> local[pos] & 1) == 0) h += minDist[pos];
            }
            return h + (n - count) * (minDist[c] + 1);
        }

        // player's area: flood fill over the player cells without boxes
        var areaMark = new int[len];
        int areaStamp = 0;
        var stack = new int[len];
        int FillArea(ulong boxes, int start)
        {
            areaStamp++;
            int sp = 0, min = start;
            areaMark[start] = areaStamp;
            stack[sp++] = start;
            while (sp > 0)
            {
                int pos = stack[--sp];
                if (pos < min) min = pos;
                for (int k = 0; k < 4; k++)
                {
                    int q = pos + off[k];
                    if (areaMark[q] == areaStamp || !IsPlayerCell(q) || HasBox(boxes, q)) continue;
                    areaMark[q] = areaStamp;
                    stack[sp++] = q;
                }
            }
            return min;
        }
        bool InArea(int pos) => areaMark[pos] == areaStamp;

        // 2x2 freeze: the new box position is part of a 2x2 square of walls/boxes with a box that is not on a goal
        bool Solid(ulong boxes, int pos) => !IsBoxCell(pos) || HasBox(boxes, pos);
        bool Is2x2Deadlock(ulong boxes, int pos)
        {
            int w = off[3];
            foreach (var corner in (ReadOnlySpan<int>)[pos, pos - 1, pos - w, pos - w - 1])
            {
                int a = corner, b = corner + 1, cc = corner + w, d = corner + w + 1;
                if (!Solid(boxes, a) || !Solid(boxes, b) || !Solid(boxes, cc) || !Solid(boxes, d)) continue;
                foreach (var x in (ReadOnlySpan<int>)[a, b, cc, d])
                    if (HasBox(boxes, x) && (goalMask >> local[x] & 1) == 0) return true;
            }
            return false;
        }

        var nodes = new List<Node>();
        var visited = new Dictionary<(ulong, int), int>();
        var open = new PriorityQueue<int, int>();

        int AddNode(ulong boxes, int playerStart, int g, int parent, int eventBox, int eventDir)
        {
            int player = FillArea(boxes, playerStart);
            if (visited.ContainsKey((boxes, player))) return -1;
            int h = Heuristic(boxes);
            if (h >= HeuristicDistances.Unreachable) return -1;
            int id = nodes.Count;
            nodes.Add(new Node { boxes = boxes, player = player, g = g, parent = parent, eventBox = eventBox, eventDir = eventDir });
            visited[(boxes, player)] = id;
            open.Enqueue(id, g + 2 * h);
            return id;
        }

        AddNode(0, e, 0, -1, -1, 0);
        int found = -1;
        while (open.Count > 0)
        {
            if (nodes.Count > MaxRoomStates) { why = $"room search exceeded {MaxRoomStates:N0} states"; return null; }
            int id = open.Dequeue();
            var node = nodes[id];
            if (node.boxes == goalMask) { found = id; break; }

            FillArea(node.boxes, node.player);
            // copy the area, the children's FillArea calls overwrite it
            var area = cells.Where(InArea).ToList();
            bool entryReachable = InArea(e);

            // spawn a box at C (the main phase just pushed it there from E)
            if (entryReachable && (node.boxes & cBit) == 0 && BitOperations.PopCount(node.boxes) < n)
                AddNode(node.boxes | cBit, e, node.g + 1, id, -1, 0);

            // pushes
            var areaSet = new HashSet<int>(area);
            if (entryReachable) areaSet.Add(e);
            for (ulong bb = node.boxes; bb != 0; bb &= bb - 1)
            {
                int pos = cells[BitOperations.TrailingZeroCount(bb)];
                for (int k = 0; k < 4; k++)
                {
                    int from = pos - off[k], to = pos + off[k];
                    if (!areaSet.Contains(from) || !IsBoxCell(to) || HasBox(node.boxes, to) || level.pushDeadCells[to]) continue;
                    ulong next = node.boxes & ~(1UL << local[pos]) | (1UL << local[to]);
                    if (Is2x2Deadlock(next, to)) continue;
                    AddNode(next, pos, node.g + 1, id, pos, k);
                }
            }
        }
        if (found < 0) { why = $"no packing order found ({nodes.Count:N0} states)"; return null; }

        // reconstruct: the events from the start to the solution, split at the spawns
        var events = new List<Node>();
        for (int id = found; nodes[id].parent >= 0; id = nodes[id].parent) events.Add(nodes[id]);
        events.Reverse();

        var plan = new List<List<(int, int)>>();
        foreach (var ev in events)
        {
            if (ev.eventBox < 0) plan.Add([]);
            else plan[^1].Add((ev.eventBox, ev.eventDir));
        }
        why = null;
        Console.WriteLine($"Goal room: room search {nodes.Count:N0} states");
        return plan;
    }

    // ------------------------------------------------------------------------------------------------ main phase

    public class MainLevel
    {
        public Level level;
        public string text;
        public int padLeft, padTop, originalWidth;
        public int chokePoint;          // C in the main level's coordinates
        public bool[] isCorridor;       // the virtual corridor cells (main level coordinates)

        public int ToOriginal(int mainPos)
        {
            int x = mainPos % level.width - padLeft, y = mainPos / level.width - padTop;
            return y * originalWidth + x;
        }
    }

    public static MainLevel BuildMainLevel(Level level, GoalRoom room, out string why)
    {
        int w = level.width, h = level.table.Length / w;
        int n = level.goalPositions.Length;
        int cx = room.ChokePoint % w, cy = room.ChokePoint / w;
        var (dx, dy) = room.Direction switch { 0 => (-1, 0), 1 => (1, 0), 2 => (0, -1), _ => (0, 1) };

        bool Inside(int x, int y) => x >= 0 && y >= 0 && x < w && y < h;
        // a floor cell outside the room (the corridor must not touch those, except through C)
        bool OutsideFloor(int x, int y) => Inside(x, y) && !level.table[y * w + x].has(Cell.Wall) && !room.InRoom[y * w + x] && y * w + x != room.ChokePoint;

        // corridor cells i = 1..n behind C, and the closing wall at i = n+1
        for (int i = 1; i <= n + 1; i++)
        {
            int x = cx + i * dx, y = cy + i * dy;
            if (OutsideFloor(x, y)) { why = "the corridor would cross the outside area"; return null; }
            if (i <= n && (OutsideFloor(x + dy, y + dx) || OutsideFloor(x - dy, y - dx)))
            {
                why = "the corridor would touch the outside area"; return null;
            }
        }

        int endX = cx + (n + 1) * dx, endY = cy + (n + 1) * dy;
        int padLeft = Math.Max(0, -endX), padRight = Math.Max(0, endX - (w - 1));
        int padTop = Math.Max(0, -endY), padBottom = Math.Max(0, endY - (h - 1));
        int nw = w + padLeft + padRight, nh = h + padTop + padBottom;

        var grid = new char[nh, nw];
        for (int y = 0; y < nh; y++) for (int x = 0; x < nw; x++) grid[y, x] = '#';
        for (int i = 0; i < level.table.Length; i++)
        {
            int x = i % w + padLeft, y = i / w + padTop;
            grid[y, x] = level.table[i].has(Cell.Wall) || room.InRoom[i] ? '#' : ' ';
        }
        foreach (var b in level.boxPositions) grid[b / w + padTop, b % w + padLeft] = '$';
        grid[level.playerPosition / w + padTop, level.playerPosition % w + padLeft] = '@';

        var corridorCells = new List<(int x, int y)>();
        for (int i = 1; i <= n; i++)
        {
            int x = cx + i * dx + padLeft, y = cy + i * dy + padTop;
            grid[y, x] = '.';
            corridorCells.Add((x, y));
        }

        var sb = new StringBuilder();
        for (int y = 0; y < nh; y++) { for (int x = 0; x < nw; x++) sb.Append(grid[y, x]); sb.Append('\n'); }
        var text = sb.ToString();

        var main = new MainLevel
        {
            level = Level.Parse(text),      // NOTE: overwrites the static Level.DirOffset
            text = text,
            padLeft = padLeft,
            padTop = padTop,
            originalWidth = w,
        };
        main.chokePoint = (cy + padTop) * nw + cx + padLeft;
        main.isCorridor = new bool[main.level.table.Length];
        foreach (var (x, y) in corridorCells) main.isCorridor[y * nw + x] = true;
        main.level.sinkCorridor = main.isCorridor;
        why = null;
        return main;
    }

    // ------------------------------------------------------------------------------------------------ combine

    public static List<(int box, int dir)> Combine(MainLevel main, List<Move> mainPushes, List<List<(int box, int dir)>> plan, out string why)
    {
        int mw = main.level.width;
        int[] mainOff = [-1, 1, -mw, mw];
        var result = new List<(int, int)>();
        int k = 0;
        foreach (var m in mainPushes)
        {
            int box = m.BoxPos, dir = m.Direction;
            if (box == main.chokePoint || main.isCorridor[box]) continue;    // inside the virtual corridor
            result.Add((main.ToOriginal(box), dir));
            if (box + mainOff[dir] == main.chokePoint)
            {
                if (k >= plan.Count) { why = "more boxes arrived at the choke point than the plan has"; return null; }
                result.AddRange(plan[k++]);
            }
        }
        if (k != plan.Count) { why = $"only {k} of {plan.Count} boxes arrived at the choke point"; return null; }
        why = null;
        return result;
    }

    /// <summary>Replays the pushes on the original level and generates the full move string (walking + pushes).</summary>
    public static string PushesToMoves(Level level, int[] off, List<(int box, int dir)> pushes, out string why)
    {
        int len = level.table.Length;
        var boxes = new bool[len];
        foreach (var b in level.boxPositions) boxes[b] = true;
        int player = level.playerPosition;
        var sb = new StringBuilder();
        var prev = new int[len];
        var queue = new int[len];

        foreach (var (box, dir) in pushes)
        {
            int target = box + off[dir], from = box - off[dir];
            if (!boxes[box] || boxes[target] || level.table[target].has(Cell.Wall)) { why = $"invalid push of box {box}"; return null; }

            // BFS walk from the player to `from`
            Array.Fill(prev, -2);
            int head = 0, tail = 0;
            queue[tail++] = player; prev[player] = -1;
            while (head < tail && prev[from] == -2)
            {
                int pos = queue[head++];
                for (int k = 0; k < 4; k++)
                {
                    int q = pos + off[k];
                    if (prev[q] != -2 || boxes[q] || level.table[q].has(Cell.Wall)) continue;
                    prev[q] = pos;
                    queue[tail++] = q;
                }
            }
            if (prev[from] == -2) { why = $"the player can't reach {from} to push box {box}"; return null; }

            var path = new StringBuilder();
            for (int pos = from; prev[pos] >= 0; pos = prev[pos])
            {
                int d = Array.IndexOf(off, pos - prev[pos]);
                path.Insert(0, "lrud"[d]);
            }
            sb.Append(path);
            sb.Append("LRUD"[dir]);
            boxes[box] = false;
            boxes[target] = true;
            player = box;
        }
        why = null;
        return sb.ToString();
    }
}
