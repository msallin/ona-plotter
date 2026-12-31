using System.Text.Json;

namespace OnaPlotter.Utilities;

/// <summary>
/// Lines an edited route or ring up with the stored one it is saved over, so
/// that a point still where a stored point is keeps what the editor does not
/// show (its altitude, its <c>coordinatesMeta</c> entry).
/// </summary>
internal static class StoredPoints
{
    /// <summary>Whether two lists of points are the same, to the
    /// digit.</summary>
    public static bool Same(double[][] a, double[][] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (!a[i].AsSpan().SequenceEqual(b[i])) return false;
        return true;
    }

    /// <summary>For each edited point, the index of the stored point at the
    /// same position, -1 without one. By position rather than by the editor's
    /// point mapping, so a restored draft and a resource another client
    /// changed meanwhile line up as well. The compare is exact: an unmoved
    /// point comes back as the doubles it was loaded with. A spot passed more
    /// than once is matched in the order passed, or in the opposite order when
    /// that fits better (a reversed route). Where the positions alone cannot
    /// tell two visits apart (one of them was removed with what lay between, or
    /// the points read the same both ways), <paramref name="countAlike"/>
    /// decides, or else it is the earlier one: the same spot, so nothing of
    /// another place.
    /// <code>
    /// stored [A, B, C, B, D], edited [A, C, B, X, D] -> [0, 2, 3, -1, 4]
    /// </code></summary>
    /// <param name="stored">The stored points.</param>
    /// <param name="edited">The edited ones.</param>
    /// <param name="countAlike">For the indices of one direction, how many
    /// edited points are like the stored ones there in what else is known of
    /// them. Asked only when both directions fit equally well.</param>
    public static int[] Match(double[][] stored, double[][] edited, Func<int[], int>? countAlike = null)
    {
        var visits = new Dictionary<(double, double), List<int>>(stored.Length);
        bool repeats = false;
        for (int i = 0; i < stored.Length; i++)
        {
            var at = (stored[i][0], stored[i][1]);
            if (visits.TryGetValue(at, out var list))
            {
                list.Add(i);
                repeats = true;
            }
            else visits.Add(at, [i]);
        }

        var (forward, inOrder) = Pass(visits, edited, -1, 1);
        if (!repeats) return forward;
        var (backward, inOppositeOrder) = Pass(visits, edited, stored.Length, -1);
        bool isReversed = inOppositeOrder == inOrder && countAlike is not null
            ? countAlike(backward) > countAlike(forward)
            : inOppositeOrder > inOrder;
        return isReversed ? backward : forward;
    }

    /// <summary>The items of a stored array at <paramref name="indices"/>;
    /// null where the index is outside it.</summary>
    public static JsonElement?[]? At(JsonElement? array, int[] indices)
    {
        if (array is not { ValueKind: JsonValueKind.Array } stored) return null;
        // Copied once: reading an item by its index walks the array to it.
        var items = stored.EnumerateArray().ToArray();
        return Array.ConvertAll(indices, i => i >= 0 && i < items.Length ? items[i] : (JsonElement?)null);
    }

    // Matches each point with the nearest visit past the one before it, else
    // with the first visit there is, and counts those found in order.
    private static (int[] At, int InOrder) Pass(Dictionary<(double, double), List<int>> visits, double[][] edited,
        int last, int direction)
    {
        var result = new int[edited.Length];
        int inOrder = 0;
        for (int k = 0; k < edited.Length; k++)
        {
            var p = edited[k];
            if (!visits.TryGetValue((p[0], p[1]), out var list))
            {
                result[k] = -1;
                continue;
            }
            int from = last;
            int next = direction > 0 ? list.FindIndex(i => i > from) : list.FindLastIndex(i => i < from);
            if (next >= 0) inOrder++;
            result[k] = last = list[Math.Max(next, 0)];
        }
        return (result, inOrder);
    }
}
