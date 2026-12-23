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
    /// <summary>The destination pulse moved, appeared or disappeared.</summary>
    Pulse = 2,
    /// <summary>The arrival ring moved, resized, appeared or
    /// disappeared.</summary>
    Ring = 4,
    /// <summary>The pulse appeared, so its pings start now
    /// (<see cref="DestinationPulse.RingAt"/>): on the first update, the
    /// first after <see cref="CourseLineGeometry.Clear"/>, and the first
    /// after the suppression is lifted. A leg advance moves the pulse
    /// without this flag, so the pings do not replay per waypoint.</summary>
    PulseStarted = 8,
}

/// <summary>
/// The active-course overlay of <c>courseLineLayer.js</c>: the bearing
/// line from the boat to the next waypoint, the pulse at the destination
/// and the helm's arrival-radius ring around it, built from the frame's
/// <see cref="FrameCourseLine"/>.
///
/// <para><b>Diffing.</b> <c>setCourseLine</c> runs on every position
/// update (1-10 Hz), while the waypoint and the radius change only on a
/// leg advance or a settings change. As in the Leaflet layer, each part
/// depends only on its own inputs: the bearing line on both ends, the
/// pulse on the destination, the ring on the destination and the radius.
/// An update recomputes, and reports, only the parts whose inputs
/// changed, so a moving boat costs nothing beyond its one projection per
/// frame, and the ring's <see cref="RingSegments"/> great-circle points
/// are built only when the destination or the radius changes.</para>
///
/// <para><b>Pulse suppression.</b> While the active-route layer draws its
/// own marker at the same waypoint (<c>setCoursePulseSuppressed</c>) the
/// pulse is not drawn; it comes back, with fresh pings, on the first
/// update after the suppression is lifted.</para>
///
/// <para><b>Deviations from Leaflet.</b> The destination is placed in the
/// world copy nearest the boat, so a course across the antimeridian runs
/// the short way (Leaflet draws it the long way round the world). The ring
/// is a true geodesic circle (<see cref="VectorGeometry.Circle"/>) rather
/// than Leaflet's projected ellipse; the two agree to well under a pixel.
/// The pulse sits exactly on the waypoint (see
/// <see cref="DestinationPulse"/>).</para>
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
    private bool _pulseSuppressed;

    /// <summary>Whether the course is drawn: an <see cref="Update"/> since
    /// construction or the last <see cref="Clear"/>.</summary>
    public bool IsDrawn { get; private set; }

    /// <summary>Boat to destination; meaningful while
    /// <see cref="IsDrawn"/>.</summary>
    public WorldSegment Bearing { get; private set; }

    /// <summary>Where the destination pulse sits: the bearing line's end.</summary>
    public WorldPoint Destination => Bearing.End;

    /// <summary>Whether the pulse is drawn: the course is drawn and the
    /// pulse is not suppressed.</summary>
    public bool HasPulse { get; private set; }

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
        bool pulseStarts = !_pulseSuppressed && !HasPulse;
        if (!boatMoved && !wpMoved && !radiusChanged && !pulseStarts) return CourseLineChanges.None;

        var boatWorld = boatMoved ? boat.World : Bearing.Start;
        var wpWorld = wpMoved ? Projection.ToWorld(course.WpLat, course.WpLon) : _wpWorld;
        double shift = VectorGeometry.WorldsAway(wpWorld.X, boatWorld.X);
        bool destinationMoved = wpMoved || shift != _wpWorldShift;
        bool hasRing = course.ArrivalRadiusMeters > 0;
        bool ringChanged = hasRing != HasRing || (hasRing && (destinationMoved || radiusChanged));

        var changes = CourseLineChanges.None;
        if (boatMoved || destinationMoved) changes |= CourseLineChanges.Bearing;
        if (pulseStarts) changes |= CourseLineChanges.Pulse | CourseLineChanges.PulseStarted;
        else if (HasPulse && destinationMoved) changes |= CourseLineChanges.Pulse;
        if (ringChanged) changes |= CourseLineChanges.Ring;
        if (hasRing && ringChanged) WriteRing(course, shift);

        IsDrawn = true;
        _boat = boat;
        _course = course;
        _wpWorld = wpWorld;
        _wpWorldShift = shift;
        HasPulse = !_pulseSuppressed;
        HasRing = hasRing;
        Bearing = new WorldSegment(boatWorld, new WorldPoint(wpWorld.X - shift, wpWorld.Y));
        return changes;
    }

    /// <summary>
    /// Suppresses the pulse while the active-route layer draws its own
    /// marker at the waypoint, or lifts the suppression. Suppressing
    /// removes a drawn pulse at once; lifting it draws nothing until the
    /// next <see cref="Update"/>, which starts the pulse afresh.
    /// </summary>
    /// <returns><see cref="CourseLineChanges.Pulse"/> when a drawn pulse
    /// was removed, else <see cref="CourseLineChanges.None"/>.</returns>
    public CourseLineChanges SetPulseSuppressed(bool suppressed)
    {
        _pulseSuppressed = suppressed;
        if (!suppressed || !HasPulse) return CourseLineChanges.None;
        HasPulse = false;
        return CourseLineChanges.Pulse;
    }

    /// <summary>Removes the course (navigation stopped, a palette change
    /// that rebuilds the parts, a page teardown); the next
    /// <see cref="Update"/> reports every part as new. The pulse
    /// suppression belongs to the active route and stays as it is.</summary>
    public void Clear()
    {
        IsDrawn = false;
        HasPulse = false;
        HasRing = false;
    }

    private void WriteRing(in FrameCourseLine course, double shift)
    {
        VectorGeometry.Circle(course.WpLat, course.WpLon, course.ArrivalRadiusMeters, _ring);
        if (shift == 0) return;
        for (int i = 0; i < _ring.Length; i++) _ring[i] = new WorldPoint(_ring[i].X - shift, _ring[i].Y);
    }
}

/// <summary>One frame of the destination pulse's expanding ring, in CSS
/// pixels about the destination.</summary>
/// <param name="OuterRadiusPx">Outer edge of the ring's stroke.</param>
/// <param name="StrokeWidthPx">Stroke width, inward from the outer edge.</param>
/// <param name="Opacity">Multiplies the ring colour's own alpha (0.9 of
/// the bearing colour); 0 means nothing to draw.</param>
public readonly record struct PulseRing(double OuterRadiusPx, double StrokeWidthPx, double Opacity);

/// <summary>
/// The pulsing destination marker of <c>.active-wp-pulse</c> in
/// <c>app.css</c>, the marker both <c>courseLineLayer.js</c> and
/// <c>activeRouteLayer.js</c> place at the next waypoint, in screen
/// pixels (it does not scale with the chart).
///
/// <para>The page sizes every box border-box (Bootstrap's
/// <c>*, ::before, ::after</c> rule), so the 24 px marker is a disc in the
/// bearing colour of radius <see cref="DotFillRadiusPx"/> with a 2 px
/// white border out to <see cref="DotRadiusPx"/>. Over it a ring (the
/// <c>::before</c>, <c>inset: -2px</c> on the marker's 20 px padding box)
/// starts on that border (outer radius 12 px, 2 px stroke) and pings: each
/// <see cref="PingMs"/> it grows to twice its size with the CSS
/// <c>ease-out</c> curve while fading from 0.85 to 0 over the first 80 %,
/// then stays invisible for the rest. After <see cref="Pings"/> pings
/// (<see cref="AnimationMs"/>) the animation ends and the ring rests on
/// the border at full opacity (<see cref="Rest"/>), so an hours-long
/// passage runs no animation. Under <c>prefers-reduced-motion</c> it is
/// always at rest.</para>
///
/// <para><b>Deviation from Leaflet.</b> The course-line layer puts the
/// 24 px marker in a 16 px divIcon box anchored at the box's centre, so
/// Leaflet draws its pulse 4 px right of and below the waypoint (the
/// active-route layer's 24 px box is centred). Here it is centred.</para>
/// </summary>
public static class DestinationPulse
{
    /// <summary>Radius of the marker's filled disc.</summary>
    public const double DotFillRadiusPx = 10.0;

    /// <summary>Outer radius of the marker, white border included.</summary>
    public const double DotRadiusPx = 12.0;

    /// <summary>Duration of one ping (<c>wp-ping 1.5s</c>).</summary>
    public const double PingMs = 1500.0;

    /// <summary>Number of pings before the ring rests.</summary>
    public const int Pings = 8;

    /// <summary>Time from the marker's placement to the ring's rest.</summary>
    public const double AnimationMs = PingMs * Pings;

    // The ring rests on the marker's border.
    private const double RestRadiusPx = DotRadiusPx;
    private const double StrokePx = 2.0;
    private const double StartOpacity = 0.85;
    // The keyframes reach their end state (scale 2, opacity 0) at 80 %.
    private const double GrowFraction = 0.8;

    /// <summary>The ring once the pings are over, or with reduced motion.</summary>
    public static PulseRing Rest { get; } = new(RestRadiusPx, StrokePx, 1.0);

    /// <summary>
    /// The ring <paramref name="elapsedMs"/> after the pulse appeared
    /// (<see cref="CourseLineChanges.PulseStarted"/>). The layer keeps
    /// drawing frames until <see cref="AnimationMs"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The time is negative
    /// or NaN (the frame clock does not run backwards).</exception>
    public static PulseRing RingAt(double elapsedMs)
    {
        if (!(elapsedMs >= 0)) throw new ArgumentOutOfRangeException(nameof(elapsedMs), elapsedMs, "must be zero or more");
        if (elapsedMs >= AnimationMs) return Rest;
        double progress = elapsedMs % PingMs / (PingMs * GrowFraction);
        if (progress >= 1) return new PulseRing(2 * RestRadiusPx, 2 * StrokePx, 0);
        double eased = EaseOut(progress);
        double scale = 1 + eased;
        return new PulseRing(RestRadiusPx * scale, StrokePx * scale, StartOpacity * (1 - eased));
    }

    // CSS `ease-out`, cubic-bezier(0, 0, 0.58, 1): with control points
    // (0, 0) and (0.58, 1) the curve is x(s) = 1.74 s^2 - 0.74 s^3,
    // y(s) = 3 s^2 - 2 s^3. x rises monotonically on [0, 1], so bisection
    // finds s for the given x; 40 halvings put s within 1e-12.
    // Example: x 0.5 -> s 0.5536 -> y 0.6846.
    private static double EaseOut(double x)
    {
        double lo = 0, hi = 1;
        for (int i = 0; i < 40; i++)
        {
            double mid = 0.5 * (lo + hi);
            if (mid * mid * (1.74 - 0.74 * mid) < x) lo = mid;
            else hi = mid;
        }
        double s = 0.5 * (lo + hi);
        return s * s * (3 - 2 * s);
    }
}
