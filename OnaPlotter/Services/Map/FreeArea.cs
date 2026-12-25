using OnaPlotter.Engine;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The part of the chart the HUD leaves free, for a camera fit and for a
/// followed boat (<see cref="HudBoxes"/>): the largest upright rectangle that
/// none of the HUD's boxes reaches into.
/// <para>Example: a 1280 x 800 chart with 200 x 100 cards in the four corners
/// and a 400 x 60 bar at the bottom centre. Between the cards, above the bar,
/// 880 x 740 is free; below and above them 1280 x 600. The latter is larger,
/// so the insets are 100 at the top and 100 at the bottom.</para>
/// </summary>
public static class FreeArea
{
    /// <summary>The least width and height, CSS px, of a free rectangle worth
    /// fitting into. A smaller one would shrink what is fitted to a dot between
    /// the cards; the whole chart, partly covered, shows more then.</summary>
    public const double MinSidePx = 200;

    /// <summary>The insets of the largest free rectangle, or none when none
    /// has <paramref name="minSidePx"/> on both sides.</summary>
    /// <param name="measured">The chart's width and height, then left, top,
    /// right and bottom of each HUD box from the chart's top-left corner, CSS
    /// px (<c>measureOverlays</c> in <c>hudLayout.js</c>).</param>
    public static FitInsets Find(ReadOnlySpan<double> measured, double minSidePx = MinSidePx)
    {
        if (measured.Length < 2) return default;
        double width = measured[0], height = measured[1];
        var boxes = new List<(double Left, double Top, double Right, double Bottom)>();
        for (var rest = measured[2..]; rest.Length >= 4; rest = rest[4..])
            boxes.Add((rest[0], rest[1], rest[2], rest[3]));
        // Top down, so that one pass over the boxes finds the gaps between them.
        boxes.Sort(static (a, b) => a.Top.CompareTo(b.Top));

        // The sides of the largest rectangle each lie on the chart's edge or on
        // a box. So every left edge is tried with every right edge, and between
        // the two the gaps from the top down.
        FitInsets best = default;
        double bestArea = 0;
        for (int l = -1; l < boxes.Count; l++)
        {
            double left = l < 0 ? 0 : Math.Max(0, boxes[l].Right);
            for (int r = -1; r < boxes.Count; r++)
            {
                double right = r < 0 ? width : Math.Min(width, boxes[r].Left);
                if (right - left < minSidePx) continue;
                double top = 0;
                foreach (var box in boxes)
                {
                    if (box.Left >= right || box.Right <= left) continue;
                    Take(left, top, right, Math.Min(height, box.Top));
                    top = Math.Max(top, box.Bottom);
                }
                Take(left, top, right, height);
            }
        }
        return best;

        void Take(double left, double top, double right, double bottom)
        {
            double area = (right - left) * (bottom - top);
            if (bottom - top < minSidePx || area <= bestArea) return;
            bestArea = area;
            best = new FitInsets(left, top, width - right, height - bottom);
        }
    }

    /// <summary>Whether none of the boxes reaches into what
    /// <paramref name="insets"/> leave of the chart.</summary>
    public static bool IsFree(ReadOnlySpan<double> measured, FitInsets insets) =>
        measured.Length >= 2
        && !IsTouched(measured, insets.Left, insets.Top, measured[0] - insets.Right, measured[1] - insets.Bottom);

    /// <summary>Whether one of the boxes reaches into the rectangle, chart px;
    /// one that only shares an edge does not.</summary>
    public static bool IsTouched(ReadOnlySpan<double> measured, double left, double top, double right, double bottom)
    {
        for (int i = 2; i + 4 <= measured.Length; i += 4)
            if (measured[i] < right && measured[i + 1] < bottom && measured[i + 2] > left && measured[i + 3] > top)
                return true;
        return false;
    }
}
