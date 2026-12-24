using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>What a <see cref="CourseLineGeometry"/> call changed. Each
/// flag names one drawn part, so the layer re-uploads only that part.</summary>
[Flags]
public enum CourseLineChanges
{
    None = 0,
    /// <summary>The bearing line (boat to destination) moved or
    /// appeared.</summary>
    Bearing = 1,
    /// <summary>The destination marker moved, appeared or
    /// disappeared.</summary>
    Marker = 2,
    /// <summary>The arrival ring moved, resized, appeared or
    /// disappeared.</summary>
    Ring = 4,
}

/// <summary>
/// The active-course overlay of <c>courseLineLayer.js</c>: the bearing
/// line from the boat to the next waypoint, the marker at the destination
/// and the helm's arrival-radius ring around it, built from the frame's
/// <see cref="FrameCourseLine"/>.
///
/// <para><b>Diffing.</b> <c>setCourseLine</c> runs on every position
/// update (1-10 Hz), while the waypoint and the radius change only on a
/// leg advance or a settings change. As in the Leaflet layer, each part
/// depends only on its own inputs: the bearing line on both ends, the
/// marker on the destination, the ring on the destination and the radius.
/// An update recomputes, and reports, only the parts whose inputs
/// changed, so a moving boat costs nothing beyond its one projection per
/// frame, and the ring's <see cref="RingSegments"/> great-circle points
/// are built only when the destination or the radius changes.</para>
///
/// <para><b>Marker suppression.</b> While the active-route layer draws its
/// own marker at the same waypoint (<c>setCourseMarkerSuppressed</c>) the
/// course's is not drawn; it comes back on the first update after the
/// suppression is lifted.</para>
///
/// <para><b>Deviations from Leaflet.</b> The destination is placed in the
/// world copy nearest the boat, so a course across the antimeridian runs
/// the short way (Leaflet draws it the long way round the world). The ring
/// is a true geodesic circle (<see cref="VectorGeometry.Circle"/>) rather
/// than Leaflet's projected ellipse; the two agree to well under a pixel.</para>
///
/// <para>The stopping dim (<c>setStoppingDim</c>) and the colours are the
/// layer's: they change how the parts are drawn, not where.</para>
/// </summary>
public sealed class CourseLineGeometry
{
    /// <summary>Segments of the arrival ring. At a 1000 px radius on
    /// screen a 128-gon's chords stray 0.3 px from the circle.</summary>
    public const int RingSegments = 128;

    private readonly WorldPoint[] _ring = new WorldPoint[RingSegments + 1];

    private GeoPosition _boat;
    private FrameCourseLine _course;
    // The destination as projected, before moving it next to the boat.
    private WorldPoint _wpWorld;
    // Whole worlds subtracted from the destination's X to put it next to
    // the boat; changes only when one of them crosses the antimeridian.
    private double _wpWorldShift;
    private bool _markerSuppressed;

    /// <summary>Whether the course is drawn: an <see cref="Update"/> since
    /// construction or the last <see cref="Clear"/>.</summary>
    public bool IsDrawn { get; private set; }

    /// <summary>Boat to destination; meaningful while
    /// <see cref="IsDrawn"/>.</summary>
    public WorldSegment Bearing { get; private set; }

    /// <summary>Where the destination marker sits: the bearing line's end.</summary>
    public WorldPoint Destination => Bearing.End;

    /// <summary>Whether the marker is drawn: the course is drawn and the
    /// marker is not suppressed.</summary>
    public bool HasMarker { get; private set; }

    /// <summary>Whether the arrival ring is drawn: the radius is positive.
    /// A radius of 0 is how the helm switches the APPROACH alarm off, and
    /// the chart must not suggest an alarm that will not fire.</summary>
    public bool HasRing { get; private set; }

    /// <summary>The arrival ring as a closed ring of
    /// <see cref="RingSegments"/> + 1 points about <see cref="Destination"/>;
    /// empty without a ring. Valid until the next update.</summary>
    public ReadOnlySpan<WorldPoint> Ring => HasRing ? _ring : [];

    /// <summary>
    /// Draws the course for a new frame.
    /// </summary>
    /// <param name="boat">The projected frame fix.</param>
    /// <param name="course">The frame's next waypoint and the helm's
    /// arrival radius (0 or less draws no ring).</param>
    /// <exception cref="ArgumentOutOfRangeException">A waypoint coordinate
    /// or the radius is NaN or infinite.</exception>
    public CourseLineChanges Update(in GeoPosition boat, in FrameCourseLine course)
    {
        VectorGeometry.ThrowIfNotFinite(course.WpLat, nameof(course));
        VectorGeometry.ThrowIfNotFinite(course.WpLon, nameof(course));
        VectorGeometry.ThrowIfNotFinite(course.ArrivalRadiusMeters, nameof(course));

        bool first = !IsDrawn;
        bool boatMoved = first || !boat.Equals(_boat);
        bool wpMoved = first || !course.WpLat.Equals(_course.WpLat) || !course.WpLon.Equals(_course.WpLon);
        bool radiusChanged = first || !course.ArrivalRadiusMeters.Equals(_course.ArrivalRadiusMeters);
        bool markerAppears = !_markerSuppressed && !HasMarker;
        if (!boatMoved && !wpMoved && !radiusChanged && !markerAppears) return CourseLineChanges.None;

        var boatWorld = boatMoved ? boat.World : Bearing.Start;
        var wpWorld = wpMoved ? Projection.ToWorld(course.WpLat, course.WpLon) : _wpWorld;
        double shift = VectorGeometry.WorldsAway(wpWorld.X, boatWorld.X);
        bool destinationMoved = wpMoved || shift != _wpWorldShift;
        bool hasRing = course.ArrivalRadiusMeters > 0;
        bool ringChanged = hasRing != HasRing || (hasRing && (destinationMoved || radiusChanged));

        var changes = CourseLineChanges.None;
        if (boatMoved || destinationMoved) changes |= CourseLineChanges.Bearing;
        if (markerAppears || (HasMarker && destinationMoved)) changes |= CourseLineChanges.Marker;
        if (ringChanged) changes |= CourseLineChanges.Ring;
        if (hasRing && ringChanged) WriteRing(course, shift);

        IsDrawn = true;
        _boat = boat;
        _course = course;
        _wpWorld = wpWorld;
        _wpWorldShift = shift;
        HasMarker = !_markerSuppressed;
        HasRing = hasRing;
        Bearing = new WorldSegment(boatWorld, new WorldPoint(wpWorld.X - shift, wpWorld.Y));
        return changes;
    }

    /// <summary>
    /// Suppresses the marker while the active-route layer draws its
    /// own at the waypoint, or lifts the suppression. Suppressing removes a
    /// drawn marker at once; lifting it draws nothing until the next
    /// <see cref="Update"/>.
    /// </summary>
    /// <returns><see cref="CourseLineChanges.Marker"/> when a drawn marker
    /// was removed, else <see cref="CourseLineChanges.None"/>.</returns>
    public CourseLineChanges SetMarkerSuppressed(bool suppressed)
    {
        _markerSuppressed = suppressed;
        if (!suppressed || !HasMarker) return CourseLineChanges.None;
        HasMarker = false;
        return CourseLineChanges.Marker;
    }

    /// <summary>Removes the course (navigation stopped, a palette change
    /// that rebuilds the parts, a page teardown); the next
    /// <see cref="Update"/> reports every part as new. The marker
    /// suppression belongs to the active route and stays as it is.</summary>
    public void Clear()
    {
        IsDrawn = false;
        HasMarker = false;
        HasRing = false;
    }

    private void WriteRing(in FrameCourseLine course, double shift)
    {
        VectorGeometry.Circle(course.WpLat, course.WpLon, course.ArrivalRadiusMeters, _ring);
        if (shift == 0) return;
        for (int i = 0; i < _ring.Length; i++) _ring[i] = new WorldPoint(_ring[i].X - shift, _ring[i].Y);
    }
}
