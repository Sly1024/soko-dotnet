using System;

namespace soko;

/*
 * PI-corral pruning (forward search), see README Phase 10 and http://sokobano.de/wiki/index.php?title=Solver#PI-Corrals
 *
 * Corral: an area the player can't reach, enclosed by boxes (and walls). The corral's boxes are the boxes next to the area.
 * I-corral: every push of a corral box that can be made from outside the corral goes INTO the corral. All other boxes
 *           are treated as absent for this check (they could be moved away later).
 * PI-corral: an I-corral where the player can perform ALL legal inward pushes right now.
 *
 * If a PI-corral still needs work (a corral box not on a goal, or an empty goal inside it), one of its boxes has to be
 * pushed inwards sooner or later, and that push can't change anything outside the corral (the player's access to the
 * rest of the board doesn't shrink). So we might as well do it now: only pushes of the corral's boxes are generated.
 * If there is no legal inward push at all, the corral can never be solved: it's a corral deadlock (no children).
 *
 * Multi-room corrals: if a corral box can be pushed into, or pushed from, ANOTHER corral, the two are merged and the
 * check is repeated. Of all PI-corrals that need work, the one with the fewest boxes is used.
 *
 * "Legal" pushes exclude pushes onto dead cells. Treating a push as legal when it isn't (e.g. it creates a freeze deadlock)
 * only makes the check stricter, so it stays safe.
 *
 * The rooms (the corral areas) are numbered by PlayerReachable.CalculateRooms in a copy of the reachable table; all
 * lookups go to that copy. The sets (corral boxes, merged rooms, the best corral's boxes) are MarkedLists: a list plus an
 * "is it in the set" lookup, both cleared in O(1).
 *
 * Corral deadlocks: EVERY PI-corral that needs work is checked (not only the one with the fewest boxes): if it has no
 * legal inward push, the state is dead (no children). If one of its boxes is off a goal, it's also learned as a deadlock
 * pattern (DeadlockPatterns.cs), after removing the boxes the deadlock doesn't need (Shrink).
 */
public class PICorralPruner
{
    readonly Level level;
    readonly int[] off;

    // the rooms of the current state: a copy of the reachable table with the rooms numbered (CalculateRooms)
    readonly int[] rooms;
    int playerValue;    // rooms[pos] == playerValue: reachable; playerValue + 1 + r: room r; WALL / BOX
    int numRooms;

    // per evaluation
    readonly MarkedList merged;     // the rooms of the corral (by room number)
    MarkedList corral;              // the corral's boxes (by position)
    MarkedList best;                // the boxes of the best PI-corral so far (swapped with `corral`, no copying)

    // learning deadlock patterns (null: don't learn)
    readonly DeadlockPatternStore patterns;
    readonly MarkedList patternBoxes;   // the pattern's boxes while shrinking
    readonly int[] areaStamp;           // the pattern's area while shrinking: areaStamp[pos] == areaEpoch
    int areaEpoch;

    private enum Result { None, Found, Dead }

    public PICorralPruner(Level level, DeadlockPatternStore patterns = null)
    {
        this.level = level;
        this.patterns = patterns;
        int len = level.table.Length;
        off = [-1, 1, -level.width, level.width];
        rooms = new int[len];
        merged = new MarkedList(len, len);
        int numBoxes = level.boxPositions.Length;
        corral = new MarkedList(len, numBoxes);
        best = new MarkedList(len, numBoxes);
        patternBoxes = new MarkedList(len, numBoxes);
        areaStamp = new int[len];
    }

    /// <summary>
    /// Restricts the moves to the boxes of the best PI-corral, if there is one that needs work.
    /// The reachable map of the state must be valid (it is, right after move generation), and stays valid.
    /// </summary>
    /// <returns>the new number of moves (0 = corral deadlock)</returns>
    public int Prune(State state, Move[] moves, int count)
    {
        if (count == 0) return 0;
        var result = FindBestPICorral(state);
        if (result == Result.Dead)
        {
            Prof.Inc(Prof.C.PICorralDeadlock);
            return 0;
        }
        // (a PI-corral that needs work and isn't dead has a legal inward push the player can do now, it's in `moves`)
        if (result == Result.None || best.count == state.BoxList.Length) return count;

        int n = 0;
        for (int i = 0; i < count; i++)
        {
            if (best.IsMarked(moves[i].BoxPos)) moves[n++] = moves[i];
        }

        Prof.Inc(Prof.C.PICorralPruned);
        Prof.Inc(Prof.C.PICorralPrunedMoves, count - n);
        return n;
    }

    /// <summary>
    /// For the backward search: would the forward search (with PI-corral pruning) generate a push of the box at boxPos
    /// from this state? If not, the backward search doesn't need this state as a predecessor (see README Phase 14).
    /// The reachable map of the state must be valid.
    /// </summary>
    public bool Allows(State state, int boxPos)
    {
        var result = FindBestPICorral(state);
        if (result == Result.Dead) return false;
        return result == Result.None || best.IsMarked(boxPos);
    }

    /// <summary>
    /// Finds the PI-corral that needs work with the fewest boxes, its boxes are in `best`; or a dead PI-corral (one that
    /// needs work and has no legal inward push).
    /// </summary>
    private Result FindBestPICorral(State state)
    {
        best.ResetMarked();
        numRooms = state.reachable.CalculateRooms(rooms, out playerValue);
        if (numRooms == 0) return Result.None;

        var boxes = state.BoxList;
        int bestSize = int.MaxValue;
        for (int r = 0; r < numRooms; r++)
        {
            int inward = Evaluate(r, boxes, out bool needsWork);
            if (inward < 0 || !needsWork) continue;
            if (inward == 0)
            {
                if (patterns != null) Learn();
                return Result.Dead;
            }
            if (corral.count < bestSize)
            {
                bestSize = corral.count;
                (best, corral) = (corral, best);
                if (bestSize == 1) break;
            }
        }
        return best.count > 0 ? Result.Found : Result.None;
    }

    /// <summary>The room number of the cell, -1 if it's not in a room (reachable, wall or box).</summary>
    private int Room(int pos)
    {
        int r = rooms[pos] - playerValue - 1;     // WALL / BOX: a large positive number, never below numRooms
        return (uint)r < (uint)numRooms ? r : -1;
    }

    /// <summary>The corral's boxes: the boxes next to a cell of the merged rooms (in the order of the box list).</summary>
    private void FindCorralBoxes(int[] boxes)
    {
        corral.ResetMarked();
        foreach (var b in boxes)
        {
            for (int k = 0; k < 4; k++)
            {
                int r = Room(b + off[k]);
                if (r >= 0 && merged.IsMarked(r)) { corral.MarkPos(b); break; }
            }
        }
    }

    /// <summary>
    /// Is the corral of room `start` (merged with neighbouring rooms if needed) a PI-corral? Its boxes are in `corral`,
    /// its rooms in `merged`.
    /// </summary>
    /// <returns>-1 if it isn't a PI-corral, otherwise the number of legal inward pushes (the player can do all of them now)</returns>
    private int Evaluate(int start, int[] boxes, out bool needsWork)
    {
        needsWork = false;
        merged.ResetMarked();
        merged.MarkPos(start);

        for (int round = 0; round < numRooms; round++)
        {
            FindCorralBoxes(boxes);
            int mergeWith = -1;
            int inward = 0;
            for (int i = 0; i < corral.count && mergeWith < 0; i++)
            {
                int b = corral.list[i];
                for (int k = 0; k < 4; k++)
                {
                    int p = b - off[k], t = b + off[k];
                    int pr = Room(p), tr = Room(t);
                    if (pr >= 0 && merged.IsMarked(pr)) continue;                               // pushed from inside: not a first push
                    if (rooms[p] == PlayerReachable.WALL || corral.IsMarked(p)) continue;        // no room for the player
                    if (rooms[t] == PlayerReachable.WALL || corral.IsMarked(t) || level.pushDeadCells[t]) continue;  // impossible / illegal

                    if (tr >= 0 && merged.IsMarked(tr))     // inward
                    {
                        if (rooms[p] == playerValue) { inward++; continue; }    // the player can do it now
                        if (pr < 0) return -1;                      // blocked by an outside box
                        mergeWith = pr;                             // the player would push from another corral
                    }
                    else                                    // outward
                    {
                        if (tr < 0) return -1;                      // pushed out of the corral: not an I-corral
                        mergeWith = tr;                             // pushed into another corral
                    }
                    break;
                }
            }

            if (mergeWith < 0)
            {
                // PI-corral: does it need work? (a goal in one of its rooms is always empty: the rooms are free cells)
                for (int i = 0; i < corral.count; i++)
                    if (!level.table[corral.list[i]].has(Cell.Goal)) { needsWork = true; return inward; }
                foreach (var g in level.goalPositions)
                {
                    int r = Room(g);
                    if (r >= 0 && merged.IsMarked(r)) { needsWork = true; return inward; }
                }
                return inward;
            }

            merged.MarkPos(mergeWith);
        }
        return -1;
    }

    // ------------------------------------------------------------------------------------------- deadlock patterns

    /// <summary>
    /// The PI-corral in `corral` / `merged` is dead: shrink it to the boxes the deadlock needs and add it as a pattern.
    /// Only if one of its boxes is off a goal: if the only work left is an empty goal inside, a box standing inside the
    /// area in another state could fill it, so the pattern wouldn't hold there.
    /// </summary>
    private void Learn()
    {
        int offGoal = 0;
        for (int i = 0; i < corral.count; i++) if (!level.table[corral.list[i]].has(Cell.Goal)) offGoal++;
        if (offGoal == 0) return;

        // the pattern: the corral's boxes and the cells of its rooms
        patternBoxes.ResetMarked();
        for (int i = 0; i < corral.count; i++) patternBoxes.MarkPos(corral.list[i]);
        if (++areaEpoch == int.MaxValue) { Array.Clear(areaStamp); areaEpoch = 1; }
        for (int pos = 0; pos < rooms.Length; pos++)
        {
            int r = Room(pos);
            if (r >= 0 && merged.IsMarked(r)) areaStamp[pos] = areaEpoch;
        }

        Shrink(offGoal);

        var boxes = new int[patternBoxes.count];
        Array.Copy(patternBoxes.list, boxes, boxes.Length);
        Array.Sort(boxes);
        var area = new ulong[patterns.AreaWords];
        for (int pos = 0; pos < rooms.Length; pos++)
        {
            if (areaStamp[pos] == areaEpoch) area[pos >> 6] |= 1UL << (pos & 63);
        }
        if (patterns.Add(new DeadlockPattern(boxes, area))) Prof.Inc(Prof.C.PatternLearned);
        else Prof.Inc(Prof.C.PatternDuplicate);
    }

    private bool InArea(int pos) => areaStamp[pos] == areaEpoch;

    /// <summary>
    /// Removes the boxes the deadlock doesn't need, while possible. A box can go if
    ///   1. the area stays enclosed without it: none of its neighbours is outside (all are walls, area or pattern boxes),
    ///      its cell joins the area;
    ///   2. the rest is still dead (IsDead);
    ///   3. a box off a goal is left.
    /// </summary>
    private void Shrink(int offGoal)
    {
        bool changed = true;
        while (changed)
        {
            changed = false;
            // backwards: UnmarkPos moves the last item to the removed one's index (already tried)
            for (int i = patternBoxes.count - 1; i >= 0; i--)
            {
                int b = patternBoxes.list[i];
                bool isOffGoal = !level.table[b].has(Cell.Goal);
                if (isOffGoal && offGoal == 1) continue;

                bool enclosed = true;
                for (int k = 0; k < 4 && enclosed; k++)
                {
                    int n = b + off[k];
                    enclosed = rooms[n] == PlayerReachable.WALL || InArea(n) || patternBoxes.IsMarked(n);
                }
                if (!enclosed) continue;

                patternBoxes.UnmarkPos(b);
                areaStamp[b] = areaEpoch;
                if (IsDead())
                {
                    changed = true;
                    if (isOffGoal) offGoal--;
                    Prof.Inc(Prof.C.PatternBoxesRemoved);
                }
                else
                {
                    areaStamp[b] = 0;
                    patternBoxes.MarkPos(b);
                }
            }
        }
    }

    /// <summary>No box of the pattern can be pushed from outside the area: every push from a cell outside goes onto a
    /// wall, a pattern box or a dead cell. (Other boxes are treated as absent: they could only block more.)</summary>
    private bool IsDead()
    {
        for (int i = 0; i < patternBoxes.count; i++)
        {
            int b = patternBoxes.list[i];
            for (int k = 0; k < 4; k++)
            {
                int p = b - off[k], t = b + off[k];
                if (rooms[p] == PlayerReachable.WALL || patternBoxes.IsMarked(p) || InArea(p)) continue;    // no player from outside
                if (rooms[t] == PlayerReachable.WALL || patternBoxes.IsMarked(t) || level.pushDeadCells[t]) continue;
                return false;
            }
        }
        return true;
    }
}
