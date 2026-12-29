using System.Globalization;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>What a <see cref="CogVector.Update"/> changed.</summary>
[Flags]
public enum CogVectorChanges
{
    None = 0,
    /// <summary>The vector and its tip moved, appeared or disappeared.</summary>
    Vector = 1,
    /// <summary>The tip label's text changed, appeared or disappeared.</summary>
    Label = 2,
}

/// <summary>
/// The own COG vector: the line from the boat to where it would be after
/// the look-ahead at its course and speed over ground, its tip dot, and
/// the tip label ("10min / 1.6nm").
///
/// <para>The vector is shown only with both COG and SOG known and SOG at
/// least 0.1 m/s (<see cref="GeoMath.VectorEnd"/>). An update whose inputs
/// equal the previous one's does no work, and one whose result is unchanged
/// reports <see cref="CogVectorChanges.None"/>, so a boat at rest in harbour
/// costs nothing per fix. The ship-lines toggle is the layer's: it calls
/// <see cref="Clear"/> and stops updating.</para>
/// </summary>
public sealed class CogVector
{
    // "60min / 999.9nm" is 15 characters; a buffer this size holds any
    // realistic label, and an absurd one grows it once.
    private const int InitialLabelCapacity = 32;

    private char[] _label = new char[InitialLabelCapacity];
    private char[] _next = new char[InitialLabelCapacity];
    private int _labelLength;

    private bool _updated;
    private GeoPosition _boat;
    private double? _cogRad;
    private double? _sogMs;
    private double _minutes;
    private Unit _labelUnit = Unit.NauticalMiles;

    /// <summary>The unit of the label's distance; the next
    /// <see cref="Update"/> writes it.</summary>
    public Unit LabelUnit
    {
        get => _labelUnit;
        set
        {
            if (value == _labelUnit) return;
            _labelUnit = value;
            _updated = false;
        }
    }

    /// <summary>Whether the vector is shown.</summary>
    public bool IsVisible { get; private set; }

    /// <summary>Boat to predicted position; meaningful while
    /// <see cref="IsVisible"/>.</summary>
    public WorldSegment Segment { get; private set; }

    /// <summary>The tip label, empty while the vector is hidden. Valid
    /// until the next <see cref="Update"/> or <see cref="Clear"/>.</summary>
    public ReadOnlySpan<char> Label => _label.AsSpan(0, _labelLength);

    /// <summary>
    /// Recomputes the vector for a new frame.
    /// </summary>
    /// <param name="boat">The projected <paramref name="pos"/>.</param>
    /// <param name="pos">The frame's fix: its course over ground (radians
    /// from true north) and speed over ground (m/s), each null when
    /// unknown, carrying the smoothed values the page passed
    /// <see cref="MapFrameBuilder"/> where the helm asked for them.</param>
    /// <param name="minutes">Look-ahead (the helm's
    /// <c>OwnCogVectorMinutes</c>). A value that is not positive and
    /// finite falls back to <see cref="GeoMath.DefaultVectorMinutes"/>
    /// for both the vector and the label. The layer holds the setting and
    /// passes the last valid value.</param>
    /// <exception cref="ArgumentException"><paramref name="pos"/> is not
    /// at <paramref name="boat"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">COG or SOG is NaN or
    /// infinite.</exception>
    public CogVectorChanges Update(in GeoPosition boat, in FramePos pos, double minutes)
    {
        VectorGeometry.ThrowIfNotAt(boat, pos.Lat, pos.Lon, nameof(pos));
        double? cogRad = pos.CogTrueRad;
        double? sogMs = pos.SogMs;
        if (cogRad is double cog) VectorGeometry.ThrowIfNotFinite(cog, nameof(pos));
        if (sogMs is double sog) VectorGeometry.ThrowIfNotFinite(sog, nameof(pos));
        if (_updated && boat.Equals(_boat) && Nullable.Equals(cogRad, _cogRad)
            && Nullable.Equals(sogMs, _sogMs) && minutes.Equals(_minutes))
            return CogVectorChanges.None;
        _updated = true;
        _boat = boat;
        _cogRad = cogRad;
        _sogMs = sogMs;
        _minutes = minutes;

        if (GeoMath.VectorEnd(boat.Lat, boat.Lon, cogRad, sogMs, minutes) is not { } end) return Hide();

        var segment = new WorldSegment(boat.World, Projection.ToWorld(end.Lat, end.Lon));
        var changes = !IsVisible || segment != Segment ? CogVectorChanges.Vector : CogVectorChanges.None;
        IsVisible = true;
        Segment = segment;
        // VectorEnd returned a point, so both inputs are present.
        return changes | WriteLabel(EffectiveMinutes(minutes), sogMs!.Value);
    }

    /// <summary>Hides the vector (the ship-lines toggle, a page
    /// teardown); the next <see cref="Update"/> recomputes it.</summary>
    public void Clear()
    {
        _updated = false;
        IsVisible = false;
        _labelLength = 0;
    }

    private CogVectorChanges Hide()
    {
        var changes = (IsVisible ? CogVectorChanges.Vector : CogVectorChanges.None)
            | (_labelLength > 0 ? CogVectorChanges.Label : CogVectorChanges.None);
        IsVisible = false;
        _labelLength = 0;
        return changes;
    }

    // The same fallback GeoMath.VectorEnd applies, so the label names
    // the look-ahead the vector was drawn with.
    private static double EffectiveMinutes(double minutes) =>
        double.IsFinite(minutes) && minutes > 0 ? minutes : GeoMath.DefaultVectorMinutes;

    // Formats the label into the spare buffer and swaps it in when the
    // text differs.
    private CogVectorChanges WriteLabel(double minutes, double sogMs)
    {
        double distance = _labelUnit.FromSi(sogMs * minutes * 60.0);
        int written;
        while (!TryFormatLabel(_next, minutes, distance, _labelUnit, out written))
        {
            _next = new char[_next.Length * 2];
            _label = new char[_next.Length];
            _labelLength = 0;
        }
        if (_next.AsSpan(0, written).SequenceEqual(Label)) return CogVectorChanges.None;
        (_label, _next) = (_next, _label);
        _labelLength = written;
        return CogVectorChanges.Label;
    }

    /// <summary>
    /// Writes <c>`${minutes.toFixed(0)}min / ${distance.toFixed(1)}nm`</c>;
    /// false when <paramref name="destination"/> is too short.
    /// Example: minutes 10, distance 1.62 nm -> "10min / 1.6nm".
    /// </summary>
    internal static bool TryFormatLabel(Span<char> destination, double minutes, double distance, Unit unit, out int written)
    {
        written = 0;
        if (!Rounding.ToFixed(minutes, 0).TryFormat(destination, out int n, "F0", CultureInfo.InvariantCulture)) return false;
        written += n;
        ReadOnlySpan<char> separator = "min / ";
        if (!separator.TryCopyTo(destination[written..])) return false;
        written += separator.Length;
        if (!Rounding.ToFixed(distance, 1).TryFormat(destination[written..], out n, "F1", CultureInfo.InvariantCulture)) return false;
        written += n;
        if (!unit.Symbol.TryCopyTo(destination[written..])) return false;
        written += unit.Symbol.Length;
        return true;
    }
}
