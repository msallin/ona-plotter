using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>What a <see cref="LaylineGeometry.Update"/> changed.</summary>
[Flags]
public enum LaylineChanges
{
    None = 0,
    /// <summary>The pair from the boat moved or appeared.</summary>
    Boat = 1,
    /// <summary>The pair from the waypoint moved, appeared or
    /// disappeared.</summary>
    Waypoint = 2,
}

/// <summary>
/// The tactical laylines of <c>laylineLayer.js</c>, built from the frame's
/// <see cref="FrameLaylines"/>: a starboard and a port tack line from the
/// boat, and, with an active waypoint, the same two tacks run back from
/// the waypoint, so the helm sees where each tack would carry the boat
/// and where it meets the waypoint's layline.
///
/// <para><b>Bearings.</b> TWD is where the wind comes from, and the
/// close-hauled tacks lie TWA either side of it: starboard tack (wind on
/// the starboard bow) heads TWD - TWA, port tack TWD + TWA. Wind from
/// north with TWA 45 degrees: starboard tack heads 315, port tack 045.
/// The waypoint's lines run the reciprocal bearings, from the waypoint
/// downwind towards the boat's side. Every line is
/// <see cref="LengthMeters"/> long, straight on the Mercator plane between
/// the start and its great-circle destination, as the two-point Leaflet
/// polylines are.</para>
///
/// <para><b>Diffing.</b> The boat pair depends on the boat and the two
/// bearings, the waypoint pair on the waypoint and the two bearings, so
/// the waypoint pair mostly stays put while the boat pair follows every
/// fix. Unchanged inputs skip the great-circle math and report no change,
/// as the Leaflet layer's keys skip its <c>setLatLngs</c>.</para>
///
/// <para><b>Deviation from Leaflet.</b> The waypoint pair is placed in the
/// world copy nearest the boat, so a waypoint across the antimeridian
/// draws its laylines next to the boat's rather than a world away.</para>
///
/// <para>Colours, weights and dashes are the layer's, and so is the
/// toggle. <see cref="MapFrameBuilder"/> sends a layline record on every
/// fifth fix only, and none while the helm hides them or without a true
/// wind direction, so a frame without one leaves the laylines as drawn,
/// as Leaflet's <c>applyFrame</c> does; the layer calls
/// <see cref="Clear"/> when the helm turns them off (<c>clearLaylines</c>).</para>
/// </summary>
public sealed class LaylineGeometry
{
    /// <summary>Length of every layline: 5 nm.</summary>
    public const double LengthMeters = 5 * Format.MetersPerNm;

    private GeoPosition _boat;
    private double _starboardRad;
    private double _portRad;
    private double _wpLat;
    private double _wpLon;
    // The waypoint as projected, before moving it next to the boat.
    private WorldPoint _wpWorld;
    // Whole worlds subtracted from the waypoint pair's X to put it next
    // to the boat; changes only when one of them crosses the antimeridian.
    private double _wpWorldShift;

    /// <summary>Whether the boat pair is drawn: an <see cref="Update"/>
    /// since construction or the last <see cref="Clear"/>.</summary>
    public bool IsDrawn { get; private set; }

    /// <summary>Whether the waypoint pair is drawn: the last update
    /// carried a waypoint.</summary>
    public bool HasWaypointLines { get; private set; }

    /// <summary>Starboard tack from the boat.</summary>
    public WorldSegment BoatStarboard { get; private set; }

    /// <summary>Port tack from the boat.</summary>
    public WorldSegment BoatPort { get; private set; }

    /// <summary>Starboard tack run back from the waypoint; meaningful
    /// while <see cref="HasWaypointLines"/>.</summary>
    public WorldSegment WaypointStarboard { get; private set; }

    /// <summary>Port tack run back from the waypoint; meaningful while
    /// <see cref="HasWaypointLines"/>.</summary>
    public WorldSegment WaypointPort { get; private set; }

    /// <summary>
    /// Draws the laylines for a new frame.
    /// </summary>
    /// <param name="boat">The projected frame fix.</param>
    /// <param name="laylines">The frame's record: TWD (radians from true
    /// north, where the wind comes from), the tacking angle TWA, which
    /// <see cref="MapFrameBuilder"/> sends as a magnitude (the measured
    /// |TWA|, or 45 degrees without one), and the active waypoint if any.</param>
    /// <exception cref="ArgumentException"><paramref name="laylines"/> is
    /// not at <paramref name="boat"/>, or carries only half a waypoint.</exception>
    /// <exception cref="ArgumentOutOfRangeException">TWD, TWA or the
    /// waypoint is NaN or infinite, or TWA is negative.</exception>
    public LaylineChanges Update(in GeoPosition boat, in FrameLaylines laylines)
    {
        VectorGeometry.ThrowIfNotAt(boat, laylines.Lat, laylines.Lon, nameof(laylines));
        VectorGeometry.ThrowIfNotFinite(laylines.TwdRad, nameof(laylines));
        VectorGeometry.ThrowIfNotFinite(laylines.TwaRad, nameof(laylines));
        if (laylines.TwaRad < 0)
            throw new ArgumentOutOfRangeException(nameof(laylines), laylines.TwaRad, "TWA must be a magnitude");
        if (laylines.WpLat.HasValue != laylines.WpLon.HasValue)
            throw new ArgumentException("a waypoint needs both a latitude and a longitude", nameof(laylines));
        if (laylines.WpLat is double checkLat) VectorGeometry.ThrowIfNotFinite(checkLat, nameof(laylines));
        if (laylines.WpLon is double checkLon) VectorGeometry.ThrowIfNotFinite(checkLon, nameof(laylines));

        double starboard = laylines.TwdRad - laylines.TwaRad;
        double port = laylines.TwdRad + laylines.TwaRad;
        bool first = !IsDrawn;
        bool bearingsChanged = first || !starboard.Equals(_starboardRad) || !port.Equals(_portRad);
        bool boatMoved = first || !boat.Equals(_boat);

        var changes = LaylineChanges.None;
        if (boatMoved || bearingsChanged)
        {
            var start = boat.World;
            BoatStarboard = new WorldSegment(start, VectorGeometry.Destination(boat.Lat, boat.Lon, starboard, LengthMeters));
            BoatPort = new WorldSegment(start, VectorGeometry.Destination(boat.Lat, boat.Lon, port, LengthMeters));
            changes |= LaylineChanges.Boat;
        }
        if (laylines.WpLat is double wpLat && laylines.WpLon is double wpLon)
        {
            if (UpdateWaypointLines(boat, wpLat, wpLon, starboard, port, bearingsChanged))
                changes |= LaylineChanges.Waypoint;
        }
        else if (HasWaypointLines)
        {
            HasWaypointLines = false;
            changes |= LaylineChanges.Waypoint;
        }

        IsDrawn = true;
        _boat = boat;
        _starboardRad = starboard;
        _portRad = port;
        return changes;
    }

    /// <summary>Removes every layline (the toggle, a page teardown); the
    /// next <see cref="Update"/> draws them all again.</summary>
    public void Clear()
    {
        IsDrawn = false;
        HasWaypointLines = false;
    }

    private bool UpdateWaypointLines(in GeoPosition boat, double wpLat, double wpLon,
        double starboard, double port, bool bearingsChanged)
    {
        bool wpMoved = !HasWaypointLines || !wpLat.Equals(_wpLat) || !wpLon.Equals(_wpLon);
        var wpWorld = wpMoved ? Projection.ToWorld(wpLat, wpLon) : _wpWorld;
        double shift = VectorGeometry.WorldsAway(wpWorld.X, boat.World.X);
        if (!wpMoved && !bearingsChanged && shift == _wpWorldShift) return false;

        var start = new WorldPoint(wpWorld.X - shift, wpWorld.Y);
        var starboardEnd = VectorGeometry.Destination(wpLat, wpLon, starboard + Math.PI, LengthMeters);
        var portEnd = VectorGeometry.Destination(wpLat, wpLon, port + Math.PI, LengthMeters);
        WaypointStarboard = new WorldSegment(start, new WorldPoint(starboardEnd.X - shift, starboardEnd.Y));
        WaypointPort = new WorldSegment(start, new WorldPoint(portEnd.X - shift, portEnd.Y));
        HasWaypointLines = true;
        _wpLat = wpLat;
        _wpLon = wpLon;
        _wpWorld = wpWorld;
        _wpWorldShift = shift;
        return true;
    }
}
