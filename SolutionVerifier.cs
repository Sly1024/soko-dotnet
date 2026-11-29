using System.Collections.Generic;

namespace soko;

/// <summary>
/// Replays a solution string (l/r/u/d = walk, L/R/U/D = push) on the original level
/// and checks that every move is legal and all boxes end up on goals.
/// </summary>
public static class SolutionVerifier
{
    /// <returns>null if the solution is correct, otherwise a description of the problem</returns>
    public static string Verify(Level level, string solution)
    {
        var width = level.width;
        var boxes = new HashSet<int>(level.boxPositions);
        var player = level.playerPosition;

        for (var i = 0; i < solution.Length; i++)
        {
            var ch = solution[i];
            int offset;
            switch (char.ToLowerInvariant(ch))
            {
                case 'l': offset = -1; break;
                case 'r': offset = 1; break;
                case 'u': offset = -width; break;
                case 'd': offset = width; break;
                default: return $"invalid character '{ch}' at step {i}";
            }
            bool push = char.IsUpper(ch);

            var next = player + offset;
            if (level.table[next].has(Cell.Wall)) return $"walked into wall at step {i}";

            if (boxes.Contains(next))
            {
                if (!push) return $"walked into box without pushing at step {i}";

                var boxTarget = next + offset;
                if (level.table[boxTarget].has(Cell.Wall) || boxes.Contains(boxTarget))
                    return $"blocked push at step {i}";

                boxes.Remove(next);
                boxes.Add(boxTarget);
            }
            else if (push)
            {
                return $"push without box at step {i}";
            }

            player = next;
        }

        foreach (var goal in level.goalPositions)
        {
            if (!boxes.Contains(goal)) return $"goal {goal} has no box at the end";
        }

        return null;
    }
}
