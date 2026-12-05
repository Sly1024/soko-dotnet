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

    public PICorralPruner(Level level)
    {
        this.level = level;
        int len = level.table.Length;
        off = [-1, 1, -level.width, level.width];
        rooms = new int[len];
        merged = new MarkedList(len, len);
        int numBoxes = level.boxPositions.Length;
        corral = new MarkedList(len, numBoxes);
        best = new MarkedList(len, numBoxes);
    }

    /// <summary>
    /// Restricts the moves to the boxes of the best PI-corral, if there is one that needs work.
    /// The reachable map of the state must be valid (it is, right after move generation), and stays valid.
    /// </summary>
    /// <returns>the new number of moves (0 = corral deadlock)</returns>
    public int Prune(State state, Move[] moves, int count)
    {
        if (count <= 1) return count;
        if (!FindBestPICorral(state) || best.count == state.BoxList.Length) return count;

        int n = 0;
        for (int i = 0; i < count; i++)
        {
            if (best.IsMarked(moves[i].BoxPos)) moves[n++] = moves[i];
        }

        Prof.Inc(Prof.C.PICorralPruned);
        Prof.Inc(Prof.C.PICorralPrunedMoves, count - n);
        if (n == 0) Prof.Inc(Prof.C.PICorralDeadlock);
        return n;
    }

    /// <summary>
    /// For the backward search: would the forward search (with PI-corral pruning) generate a push of the box at boxPos
    /// from this state? If not, the backward search doesn't need this state as a predecessor (see README Phase 14).
    /// The reachable map of the state must be valid.
    /// </summary>
    public bool Allows(State state, int boxPos)
    {
        if (!FindBestPICorral(state)) return true;
        return best.IsMarked(boxPos);
    }

    /// <summary>Finds the PI-corral that needs work with the fewest boxes, its boxes are in `best`.</summary>
    private bool FindBestPICorral(State state)
    {
        best.ResetMarked();
        numRooms = state.reachable.CalculateRooms(rooms, out playerValue);
        if (numRooms == 0) return false;

        var boxes = state.BoxList;
        int bestSize = int.MaxValue;
        for (int r = 0; r < numRooms; r++)
        {
            if (Evaluate(r, boxes, out bool needsWork) && needsWork && corral.count < bestSize)
            {
                bestSize = corral.count;
                (best, corral) = (corral, best);
                if (bestSize == 1) break;
            }
        }
        return best.count > 0;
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
    /// Is the corral of room `start` (merged with neighbouring rooms if needed) a PI-corral? Its boxes are in `corral`.
    /// </summary>
    private bool Evaluate(int start, int[] boxes, out bool needsWork)
    {
        needsWork = false;
        merged.ResetMarked();
        merged.MarkPos(start);

        for (int round = 0; round < numRooms; round++)
        {
            FindCorralBoxes(boxes);
            int mergeWith = -1;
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
                        if (rooms[p] == playerValue) continue;      // the player can do it now
                        if (pr < 0) return false;                   // blocked by an outside box
                        mergeWith = pr;                             // the player would push from another corral
                    }
                    else                                    // outward
                    {
                        if (tr < 0) return false;                   // pushed out of the corral: not an I-corral
                        mergeWith = tr;                             // pushed into another corral
                    }
                    break;
                }
            }

            if (mergeWith < 0)
            {
                // PI-corral: does it need work? (a goal in one of its rooms is always empty: the rooms are free cells)
                for (int i = 0; i < corral.count; i++)
                    if (!level.table[corral.list[i]].has(Cell.Goal)) { needsWork = true; return true; }
                foreach (var g in level.goalPositions)
                {
                    int r = Room(g);
                    if (r >= 0 && merged.IsMarked(r)) { needsWork = true; return true; }
                }
                return true;
            }

            merged.MarkPos(mergeWith);
        }
        return false;
    }
}
