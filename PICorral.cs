using System;
using System.Collections.Generic;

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
 */
public class PICorralPruner
{
    readonly Level level;
    readonly int[] off;
    readonly int len;

    // corral components of the unreachable free cells
    readonly int[] compOf;       // valid if compEpoch[pos] == epoch
    readonly int[] compEpoch;
    int epoch = 0;
    readonly List<List<int>> compCells = [];
    int numComps;
    readonly int[] stack;

    // per evaluation
    readonly bool[] inSet;            // [comp]
    readonly bool[] isCorralBox;      // [pos], reset after each evaluation
    readonly List<int> corralBoxes = [];
    readonly List<int> bestBoxes = [];
    readonly List<int> mergedComps = [];

    public PICorralPruner(Level level)
    {
        this.level = level;
        len = level.table.Length;
        off = [-1, 1, -level.width, level.width];
        compOf = new int[len];
        compEpoch = new int[len];
        stack = new int[len];
        inSet = new bool[len];
        isCorralBox = new bool[len];
    }

    /// <summary>
    /// Restricts the moves to the boxes of the best PI-corral, if there is one that needs work.
    /// The reachable map of the state must be valid (it is, right after move generation).
    /// </summary>
    /// <returns>the new number of moves (0 = corral deadlock)</returns>
    public int Prune(State state, Move[] moves, int count)
    {
        if (count <= 1) return count;
        if (!FindBestPICorral(state) || bestBoxes.Count == state.BoxList.Length) return count;

        foreach (var b in bestBoxes) isCorralBox[b] = true;
        int n = 0;
        for (int i = 0; i < count; i++)
        {
            if (isCorralBox[moves[i].BoxPos]) moves[n++] = moves[i];
        }
        foreach (var b in bestBoxes) isCorralBox[b] = false;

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
        foreach (var b in bestBoxes) if (b == boxPos) return true;
        return false;
    }

    /// <summary>Finds the PI-corral that needs work with the fewest boxes, its boxes are in bestBoxes.</summary>
    private bool FindBestPICorral(State state)
    {
        var reachable = state.reachable;
        var table = reachable.table;
        var boxes = state.BoxList;

        bestBoxes.Clear();
        FindComponents(reachable, table);
        if (numComps == 0) return false;

        int bestSize = int.MaxValue;
        for (int c = 0; c < numComps; c++)
        {
            if (Evaluate(c, reachable, table, boxes, out bool needsWork) && needsWork && corralBoxes.Count < bestSize)
            {
                bestSize = corralBoxes.Count;
                bestBoxes.Clear();
                bestBoxes.AddRange(corralBoxes);
                if (bestSize == 1) { ClearCorralBoxes(); break; }
            }
            ClearCorralBoxes();
        }
        return bestBoxes.Count > 0;
    }

    private void FindComponents(PlayerReachable reachable, int[] table)
    {
        epoch++;
        numComps = 0;
        int w = level.width;
        for (int pos = w; pos < len - w; pos++)
        {
            if (compEpoch[pos] == epoch || table[pos] >= PlayerReachable.BLOCKED || reachable[pos]) continue;
            // new component
            if (compCells.Count <= numComps) compCells.Add([]);
            var cells = compCells[numComps];
            cells.Clear();
            int sp = 0;
            compEpoch[pos] = epoch; compOf[pos] = numComps; stack[sp++] = pos;
            while (sp > 0)
            {
                int p = stack[--sp];
                cells.Add(p);
                for (int k = 0; k < 4; k++)
                {
                    int q = p + off[k];
                    if (compEpoch[q] == epoch || table[q] >= PlayerReachable.BLOCKED || reachable[q]) continue;
                    compEpoch[q] = epoch; compOf[q] = numComps; stack[sp++] = q;
                }
            }
            numComps++;
        }
    }

    private int Comp(int pos) => compEpoch[pos] == epoch ? compOf[pos] : -1;

    private void ClearCorralBoxes()
    {
        foreach (var b in corralBoxes) isCorralBox[b] = false;
        corralBoxes.Clear();
    }

    /// <summary>Is the corral (component `start`, merged with neighbouring corrals if needed) a PI-corral?</summary>
    private bool Evaluate(int start, PlayerReachable reachable, int[] table, int[] boxes, out bool needsWork)
    {
        needsWork = false;
        var merged = mergedComps;    // reused, no allocation per evaluation
        merged.Clear();
        merged.Add(start);
        inSet[start] = true;
        try
        {
            for (int round = 0; round < numComps; round++)
            {
                // the corral's boxes: boxes next to a cell of the corral
                ClearCorralBoxes();
                foreach (var b in boxes)
                {
                    for (int k = 0; k < 4; k++)
                    {
                        int c = Comp(b + off[k]);
                        if (c >= 0 && inSet[c]) { isCorralBox[b] = true; corralBoxes.Add(b); break; }
                    }
                }

                int mergeWith = -1;
                bool ok = true;
                foreach (var b in corralBoxes)
                {
                    for (int k = 0; k < 4 && ok && mergeWith < 0; k++)
                    {
                        int p = b - off[k], t = b + off[k];
                        int pc = Comp(p), tc = Comp(t);
                        if (pc >= 0 && inSet[pc]) continue;                  // pushed from inside: not a first push
                        if (table[p] == PlayerReachable.WALL || isCorralBox[p]) continue;  // no room for the player
                        if (table[t] == PlayerReachable.WALL || isCorralBox[t] || level.pushDeadCells[t]) continue;  // impossible / illegal

                        bool inward = tc >= 0 && inSet[tc];
                        if (inward)
                        {
                            if (reachable[p]) continue;                       // the player can do it now
                            if (pc >= 0) mergeWith = pc;                      // the player would push from another corral
                            else ok = false;                                  // blocked by an outside box
                        }
                        else
                        {
                            if (tc >= 0) mergeWith = tc;                      // pushed into another corral
                            else ok = false;                                  // pushed out of the corral: not an I-corral
                        }
                    }
                    if (!ok || mergeWith >= 0) break;
                }

                if (!ok) return false;
                if (mergeWith < 0)
                {
                    // PI-corral: does it need work?
                    foreach (var b in corralBoxes)
                        if (!level.table[b].has(Cell.Goal)) { needsWork = true; return true; }
                    foreach (var c in merged)
                        foreach (var cell in compCells[c])
                            if (level.table[cell].has(Cell.Goal)) { needsWork = true; return true; }
                    return true;
                }
                merged.Add(mergeWith);
                inSet[mergeWith] = true;
            }
            return false;
        }
        finally
        {
            foreach (var c in merged) inSet[c] = false;
        }
    }
}
