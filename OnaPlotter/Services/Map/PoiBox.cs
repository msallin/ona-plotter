using OnaPlotter.Engine;

namespace OnaPlotter.Services.Map;

/// <summary>The box a layer of points of interest asks for.</summary>
internal static class PoiBox
{
    /// <summary>
    /// Returns true when the bbox + zoom combination is something we
    /// can render against. Catches:
    /// <list type="bullet">
    ///   <item><description>NaN / infinity from a half-initialised
    ///     map.</description></item>
    ///   <item><description>Out-of-range latitudes.</description></item>
    ///   <item><description>Zero-area bboxes from before the map's
    ///     layout.</description></item>
    /// </list>
    /// A viewport across the antimeridian is fine, also with
    /// <c>west &gt; east</c>.
    /// </summary>
    public static bool IsRenderable(double west, double south, double east, double north, double zoom)
    {
        if (!double.IsFinite(west) || !double.IsFinite(south)
            || !double.IsFinite(east) || !double.IsFinite(north)
            || !double.IsFinite(zoom)) return false;
        if (south < -90 || north > 90) return false;
        // Lat span must be non-zero. Use a strict-greater test so a
        // bounds report with south==north (degenerate) is rejected.
        if (north <= south) return false;
        // Lon span: handle the antimeridian case where west > east
        // (the bbox wraps around). The "degenerate" case is
        // west == east AND not crossing - reject that. Crossing is
        // valid (rare but real for Pacific transits).
        if (west == east) return false;
        return true;
    }

    /// <summary>The view with <paramref name="margin"/> (a share of its span)
    /// on each side, no further than a pole or the antimeridian. A view across
    /// the antimeridian gets no margin to its sides.</summary>
    public static GeoBounds WithMargin(GeoBounds view, double margin)
    {
        double lat = (view.North - view.South) * margin;
        double lon = Math.Max(0, view.East - view.West) * margin;
        return new(
            Math.Max(-90, view.South - lat), Math.Min(view.West, Math.Max(-180, view.West - lon)),
            Math.Min(90, view.North + lat), Math.Max(view.East, Math.Min(180, view.East + lon)));
    }

    /// <summary>Whether <paramref name="box"/> has all of
    /// <paramref name="view"/>.</summary>
    public static bool Covers(GeoBounds box, GeoBounds view) =>
        box.South <= view.South && view.North <= box.North
        && box.West <= view.West && view.East <= box.East
        // One of them across the antimeridian: not comparable.
        && box.West <= box.East == view.West <= view.East;
}
