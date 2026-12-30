using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>
/// The tidal current arrow: a line from the boat in the direction the current
/// sets. Only a directional cue (the HUD shows the drift), so its length
/// grows with the drift but stays between <see cref="MinLengthMeters"/> and
/// <see cref="MaxLengthMeters"/>. Whether there is a current to show (the
/// drift cutoff) is decided upstream: <see cref="MapFrameBuilder"/> sends a
/// current record only above it. A frame without one takes the arrow off:
/// the layer calls <see cref="Clear"/>, as it does when the helm turns the
/// ship lines off.
/// </summary>
public sealed class CurrentArrow
{
    /// <summary>Metres of arrow per m/s of drift.</summary>
    public const double MetersPerDriftMs = 400.0;

    /// <summary>Shortest arrow, so a weak current is still readable.</summary>
    public const double MinLengthMeters = 200.0;

    /// <summary>Longest arrow, so a strong tide does not paint a line
    /// across the chart.</summary>
    public const double MaxLengthMeters = 1000.0;

    private FrameCurrentArrow _drawn;

    /// <summary>Whether the arrow is drawn (an <see cref="Update"/> since
    /// construction or the last <see cref="Clear"/>).</summary>
    public bool IsVisible { get; private set; }

    /// <summary>Boat to arrow end; meaningful while <see cref="IsVisible"/>.</summary>
    public WorldSegment Segment { get; private set; }

    /// <summary>The arrow length for a drift: <c>drift * 400</c> m,
    /// clamped to 200..1000 m.</summary>
    public static double LengthMeters(double driftMs) =>
        Math.Min(Math.Max(driftMs * MetersPerDriftMs, MinLengthMeters), MaxLengthMeters);

    /// <summary>
    /// Draws the arrow for a new frame; returns whether
    /// <see cref="Segment"/> changed. Identical inputs do no work.
    /// </summary>
    /// <param name="boat">The projected frame fix.</param>
    /// <param name="current">The frame's current: <c>SetRad</c>, the
    /// direction it flows towards in radians from true north, and
    /// <c>DriftMs</c>, its speed in m/s.</param>
    /// <exception cref="ArgumentException"><paramref name="current"/> is
    /// not at <paramref name="boat"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Set or drift is NaN or
    /// infinite.</exception>
    public bool Update(in GeoPosition boat, in FrameCurrentArrow current)
    {
        VectorGeometry.ThrowIfNotAt(boat, current.Lat, current.Lon, nameof(current));
        double setRad = current.SetRad;
        double driftMs = current.DriftMs;
        VectorGeometry.ThrowIfNotFinite(setRad, nameof(current));
        VectorGeometry.ThrowIfNotFinite(driftMs, nameof(current));
        if (IsVisible && current == _drawn) return false;
        var segment = new WorldSegment(boat.World,
            VectorGeometry.Destination(boat.Lat, boat.Lon, setRad, LengthMeters(driftMs)));
        // A drift change inside the clamp (0.1 -> 0.2 m/s, both 200 m)
        // leaves the arrow where it is.
        bool changed = !IsVisible || segment != Segment;
        _drawn = current;
        IsVisible = true;
        Segment = segment;
        return changed;
    }

    /// <summary>Removes the arrow; the next <see cref="Update"/> draws it
    /// again.</summary>
    public void Clear() => IsVisible = false;
}
