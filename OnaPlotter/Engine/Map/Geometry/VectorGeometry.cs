using System.Globalization;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>
/// A WGS84 position together with its <see cref="WorldPoint"/>, projected
/// once. The own-ship figures (COG vector, current arrow, course line,
/// laylines) all start at the frame's fix, which
/// <see cref="MapFrameBuilder"/> copies into each of their records, so
/// the layer projects <see cref="FramePos"/> once per frame and hands the
/// same value to each figure along with its record.
/// </summary>
public readonly struct GeoPosition : IEquatable<GeoPosition>
{
    private readonly WorldPoint _world;
    private readonly bool _isSet;

    /// <exception cref="ArgumentOutOfRangeException">Either coordinate
    /// is NaN or infinite (<see cref="Projection.ToWorld"/>).</exception>
    public GeoPosition(double latDeg, double lonDeg)
    {
        _world = Projection.ToWorld(latDeg, lonDeg);
        Lat = latDeg;
        Lon = lonDeg;
        _isSet = true;
    }

    public double Lat { get; }

    public double Lon { get; }

    /// <summary>The projected position, <c>X</c> not wrapped.</summary>
    /// <exception cref="InvalidOperationException">The value is
    /// <c>default</c>, which is not a position: its (0, 0) world point
    /// is not where lat 0, lon 0 projects to.</exception>
    public WorldPoint World => _isSet
        ? _world
        : throw new InvalidOperationException("default(GeoPosition) is not a position; construct one from a latitude and longitude");

    /// <summary>Same latitude and longitude, compared the way the Leaflet
    /// layers' diff caches compare them (<c>0</c> equals <c>-0</c>).</summary>
    public bool Equals(GeoPosition other) => Lat.Equals(other.Lat) && Lon.Equals(other.Lon);

    public override bool Equals(object? obj) => obj is GeoPosition other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Lat, Lon);

    public static bool operator ==(GeoPosition left, GeoPosition right) => left.Equals(right);

    public static bool operator !=(GeoPosition left, GeoPosition right) => !left.Equals(right);
}

/// <summary>A straight line between two world points: straight on the
/// Mercator plane, as a two-point Leaflet polyline is drawn.</summary>
public readonly record struct WorldSegment(WorldPoint Start, WorldPoint End);

/// <summary>
/// The great-circle constructions of <c>geoMath.js</c> (<c>destPoint</c>,
/// <c>vectorEnd</c>) in world units: the shared core of the own-ship
/// figures in this namespace.
///
/// <para><b>World copies.</b> A destination comes out continuous with its
/// start: <see cref="GeoMath.DestPoint"/> never wraps the longitude it
/// returns (it stays within half a turn of the start's), and
/// <see cref="Projection.ToWorld"/> does not wrap either, so a vector
/// from lon 179.99 east ends at X 1.0001, not at 0.0001. A whole figure
/// is moved to the world copy next to the camera with one
/// <see cref="Projection.UnwrapNear"/> on its start.</para>
/// </summary>
public static class VectorGeometry
{
    /// <summary>
    /// The world point reached from (<paramref name="latDeg"/>,
    /// <paramref name="lonDeg"/>) after <paramref name="meters"/> on the
    /// initial bearing <paramref name="bearingRad"/> (radians clockwise
    /// from true north), on the sphere of <see cref="GeoMath.EarthRadiusMeters"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">An argument is NaN
    /// or infinite.</exception>
    public static WorldPoint Destination(double latDeg, double lonDeg, double bearingRad, double meters)
    {
        ThrowIfNotFinite(bearingRad, nameof(bearingRad));
        ThrowIfNotFinite(meters, nameof(meters));
        var (lat, lon) = GeoMath.DestPoint(latDeg, lonDeg, bearingRad, meters);
        // A non-finite start makes a non-finite destination, which
        // ToWorld rejects.
        return Projection.ToWorld(lat, lon);
    }

    /// <summary>
    /// Writes a geodesic circle of <paramref name="radiusMeters"/> about
    /// the centre into <paramref name="destination"/> as a closed ring:
    /// <c>destination.Length - 1</c> vertices evenly spaced in bearing,
    /// clockwise from due north, and the first vertex repeated at the end.
    ///
    /// <para>Every vertex lies exactly on the circle (a
    /// <see cref="GeoMath.DestPoint"/> at the radius), on the same sphere
    /// Leaflet's <c>L.circle</c> sizes its ring on. Leaflet instead draws
    /// an ellipse in the projected plane through the circle's north and
    /// south points (which coincide with this ring's) and with its east
    /// extent taken at the ellipse centre's latitude; the two differ by a
    /// part in 10^4 of the radius at a 1 km radius in mid latitudes.</para>
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="destination"/>
    /// holds fewer than 4 points (a ring needs 3 vertices).</exception>
    /// <exception cref="ArgumentOutOfRangeException">The radius is not
    /// positive and finite, or the centre is not finite.</exception>
    public static void Circle(double latDeg, double lonDeg, double radiusMeters, Span<WorldPoint> destination)
    {
        if (destination.Length < 4)
            throw new ArgumentException("a ring needs at least 3 vertices plus the closing point", nameof(destination));
        if (!(radiusMeters > 0) || double.IsPositiveInfinity(radiusMeters))
            throw new ArgumentOutOfRangeException(nameof(radiusMeters), radiusMeters, "radius must be positive and finite");
        int vertices = destination.Length - 1;
        double step = 2.0 * Math.PI / vertices;
        for (int i = 0; i < vertices; i++)
            destination[i] = Destination(latDeg, lonDeg, i * step, radiusMeters);
        destination[vertices] = destination[0];
    }

    /// <summary>Whole worlds from <paramref name="reference"/> to <paramref name="x"/>:
    /// <c>Projection.UnwrapNear(x, reference) == x - WorldsAway(x, reference)</c>.
    /// A figure anchored at the boat subtracts it from all its points, so
    /// they move to the boat's world copy together.
    /// Example: x 0.0003 (lon -179.9), reference 0.9997 (lon 179.9) -> -1.</summary>
    internal static double WorldsAway(double x, double reference) =>
        Math.Round(x - reference, MidpointRounding.AwayFromZero);

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> for a NaN
    /// or infinite input; the geometry here never draws one (a NaN vertex
    /// vanishes from the GPU batch without a trace).</summary>
    internal static void ThrowIfNotFinite(double value, string paramName)
    {
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(paramName, value, "must be finite");
    }

    /// <summary>Throws <see cref="ArgumentException"/> unless a frame
    /// record's own copy of the fix is <paramref name="boat"/>: a figure
    /// starts at the projected boat and must not be handed another
    /// frame's record.</summary>
    internal static void ThrowIfNotAt(in GeoPosition boat, double lat, double lon, string paramName)
    {
        if (!lat.Equals(boat.Lat) || !lon.Equals(boat.Lon))
            throw new ArgumentException($"the record's fix ({lat}, {lon}) is not the boat's ({boat.Lat}, {boat.Lon})", paramName);
    }
}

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
/// the tip label ("10min / 1.6nm"), as <c>updatePosition</c> in
/// <c>leafletInterop.js</c> draws them.
///
/// <para>The vector is shown only with both COG and SOG known and SOG at
/// least 0.1 m/s (<see cref="GeoMath.VectorEnd"/>, the C# twin of
/// <c>vectorEnd</c>). An update whose inputs equal the previous one's
/// does no work, and one whose result is unchanged reports
/// <see cref="CogVectorChanges.None"/>, so a boat at rest in harbour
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
    /// for both the vector and the label. Leaflet's
    /// <c>setCogVectorMinutes</c> instead ignores such a value and keeps
    /// the last valid one, so the layer holds the setting and passes the
    /// last valid value.</param>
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
        // Same operation order as the JS, (sog * min * 60) * NM_PER_METER,
        // so a value on a rounding tie rounds the same way.
        double distNm = sogMs * minutes * 60.0 * (1.0 / Format.MetersPerNm);
        int written;
        while (!TryFormatLabel(_next, minutes, distNm, out written))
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
    /// Writes <c>`${minutes.toFixed(0)}min / ${distNm.toFixed(1)}nm`</c>;
    /// false when <paramref name="destination"/> is too short.
    /// Example: minutes 10, distance 1.62 nm -> "10min / 1.6nm".
    /// </summary>
    internal static bool TryFormatLabel(Span<char> destination, double minutes, double distNm, out int written)
    {
        written = 0;
        if (!ToFixedValue(minutes, HalvesOfWholes).TryFormat(destination, out int n, "F0", CultureInfo.InvariantCulture)) return false;
        written += n;
        ReadOnlySpan<char> separator = "min / ";
        if (!separator.TryCopyTo(destination[written..])) return false;
        written += separator.Length;
        if (!ToFixedValue(distNm, HalvesOfTenths).TryFormat(destination[written..], out n, "F1", CultureInfo.InvariantCulture)) return false;
        written += n;
        ReadOnlySpan<char> unit = "nm";
        if (!unit.TryCopyTo(destination[written..])) return false;
        written += unit.Length;
        return true;
    }

    // Half steps per unit at 0 and 1 decimals: 2 * 10^digits.
    private const double HalvesOfWholes = 2.0;
    private const double HalvesOfTenths = 20.0;

    // The value to print with "F0" (HalvesOfWholes) or "F1"
    // (HalvesOfTenths) so it reads as toFixed prints it. Both round the
    // exact binary value, except on an exact tie: there .NET rounds half
    // to even and toFixed rounds up (2.5 -> "2" against "3"). A
    // non-negative x is a tie when x * halves is exactly an odd integer,
    // which the fused multiply-add tells without rounding (the double 0.15
    // is a hair below 0.15, so 0.15 * 20 rounds to 3 but is not exactly 3);
    // a tie is replaced by the value it rounds up to.
    // Input: (2.5, 2) -> 3; (0.25, 20) -> 0.3; (0.15, 20) -> 0.15 (prints "0.1")
    internal static double ToFixedValue(double x, double halves)
    {
        double twice = Math.Round(x * halves);
        bool tie = Math.FusedMultiplyAdd(x, halves, -twice) == 0 && twice % 2 == 1;
        return tie ? (twice + 1) / halves : x;
    }
}

/// <summary>
/// The tidal current arrow: a line from the boat in the direction the
/// current sets, as <c>setCurrentArrow</c> in <c>leafletInterop.js</c>
/// draws it. Only a directional cue (the HUD shows the drift), so its
/// length grows with the drift but stays between
/// <see cref="MinLengthMeters"/> and <see cref="MaxLengthMeters"/>.
/// Whether there is a current to show (the drift cutoff) is decided
/// upstream: <see cref="MapFrameBuilder"/> sends a current record only
/// above it. A frame without one leaves the arrow as drawn, as Leaflet's
/// <c>applyFrame</c> does; the layer calls <see cref="Clear"/> on the
/// ship-lines toggle and on teardown.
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
