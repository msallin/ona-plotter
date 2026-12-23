using OnaPlotter.Utilities;

namespace OnaPlotter.Engine;

/// <summary>A point on the map viewport in CSS pixels: origin at the
/// top-left corner, X to the right, Y down (the DOM's
/// <c>offsetX/offsetY</c> frame).</summary>
public readonly record struct ScreenPoint(double X, double Y)
{
    public static ScreenPoint operator +(ScreenPoint a, ScreenPoint b) => new(a.X + b.X, a.Y + b.Y);
    public static ScreenPoint operator -(ScreenPoint a, ScreenPoint b) => new(a.X - b.X, a.Y - b.Y);

    /// <summary>Euclidean length when the point is used as a vector.</summary>
    public double Length => Math.Sqrt(X * X + Y * Y);
}

/// <summary>
/// Layout of the camera state the renderer receives once per frame
/// (<see cref="MapCamera.WriteExport"/>): <see cref="Length"/> doubles.
///
/// <para>The renderer builds each batch's matrix itself, in float64,
/// from these numbers and the batch origin <c>(ox, oy)</c>:
/// <code>
/// dx = ox - CenterX;  dy = oy - CenterY
/// a = 2 / W * Scale * Cos;   c = 2 / W * Scale * Sin
/// b = 2 / H * Scale * Sin;   d = -2 / H * Scale * Cos
/// tx = a * dx + c * dy;      ty = b * dx + d * dy
/// matrix (column-major) = [a, b, 0, 0,  c, d, 0, 0,  0, 0, 1, 0,  tx, ty, 0, 1]
/// </code>
/// The subtraction <c>origin - center</c> must happen in float64 before
/// the matrix is narrowed to float32: absolute world coordinates in a
/// float lose several pixels at zoom 18 (see
/// <see cref="MapCamera.WriteWorldToClip"/>, which computes exactly this
/// matrix in C# as the oracle the renderer's must match).</para>
/// </summary>
public static class CameraExport
{
    /// <summary>Doubles per export.</summary>
    public const int Length = 7;

    /// <summary>Centre X in world units (not wrapped).</summary>
    public const int CenterX = 0;
    /// <summary>Centre Y in world units.</summary>
    public const int CenterY = 1;
    /// <summary>CSS pixels per world unit.</summary>
    public const int Scale = 2;
    /// <summary>Sine of the bearing.</summary>
    public const int Sin = 3;
    /// <summary>Cosine of the bearing.</summary>
    public const int Cos = 4;
    /// <summary>Viewport width in CSS pixels.</summary>
    public const int ViewportWidth = 5;
    /// <summary>Viewport height in CSS pixels.</summary>
    public const int ViewportHeight = 6;
}

/// <summary>
/// The Engine A camera: centre, fractional zoom, native rotation and
/// follow mode, plus the world-to-screen and world-to-clip transforms
/// every other engine part reads. It is the single source of truth for
/// "what is on screen"; gestures, follow updates and orientation changes
/// all mutate it, the renderer only receives <see cref="WriteExport"/>.
///
/// <para><b>Conventions.</b> World units are <see cref="WorldPoint"/>
/// (z0 world = unit square). At zoom <c>z</c> one world unit spans
/// <c>256 * 2^z</c> CSS pixels, the XYZ tile convention, so integer zoom
/// shows 256 px tiles 1:1. <see cref="BearingDeg"/> is the true bearing
/// that points up on screen (0 north-up, 90 means east is up), matching
/// the course-up and head-up modes: the map turns by <c>-bearing</c>.
/// There is no pitch.</para>
///
/// <para><b>Follow mode.</b> While <see cref="FollowTarget"/> is set the
/// centre is derived: the target sits at the <see cref="FollowAnchor"/>,
/// the viewport centre moved down the screen by
/// <see cref="FollowOffsetFraction"/> of the viewport height (screen
/// axes, so the boat stays "above centre" in course-up too, and the
/// anchor follows a resize). Every zoom and turn pivots on that anchor
/// regardless of where the pinch or the cursor is, otherwise the next
/// fix would yank the view back and the helm sees the chart jump. A pan
/// breaks follow and raises <see cref="FollowDisengaged"/>
/// (<see cref="PanBreaksFollow"/>).</para>
///
/// <para><b>Viewport.</b> A non-positive width or height (a collapsed
/// panel, a hidden tab, a layout pass before the canvas has a size)
/// means "not visible": the camera keeps the last valid size so its
/// transforms stay finite, <see cref="IsVisible"/> turns false and tile
/// selection is skipped. Only NaN or infinite sizes throw: those are a
/// bug in the caller, not a layout state.</para>
///
/// <para><b>Change detection.</b> <see cref="Version"/> is the version of
/// the picture: centre, zoom, bearing, viewport size and visibility, the
/// inputs of tile selection, of the camera export and of the visible
/// bounds. A call that leaves them as they were does not bump it: a fix
/// at anchor that repeats the last position, a resize to the same size,
/// and follow-only changes that move nothing on screen (leaving follow
/// mode, a new offset that the next fix applies). The device pixel ratio
/// is deliberately not part of it: the picture in CSS pixels, the tiles
/// selected (sized in CSS pixels) and the export are the same at any
/// ratio, and the renderer takes a ratio change from <c>OnResize</c> and
/// redraws its backing store itself. Per-frame consumers poll the
/// version instead of subscribing to an event: the frame loop compares
/// it with the version its tile selections (<see cref="MapFrame"/>) and
/// its last camera export (<see cref="CameraExporter"/>) were made for,
/// so a burst of mutations between two frames costs one selection and
/// one export, and an unmoved camera costs none.</para>
///
/// <para><b>X and world copies.</b> The centre's X is not wrapped into
/// 0..1 while the camera moves: panning east across the antimeridian
/// keeps it continuous (1.01 rather than 0.01) so geometry already built
/// near the camera stays on screen. When the camera settles more than
/// <see cref="RebaseThresholdWorlds"/> worlds out, <see cref="Settle"/>
/// moves it back by whole worlds and raises <see cref="WorldRebased"/>
/// so layers re-unwrap against the new centre; the picture does not
/// change. Tile requests wrap X themselves (<see cref="Tiles.TilePyramid"/>);
/// scene layers place positions with <see cref="Projection.UnwrapNear"/>
/// against <see cref="Center"/>.</para>
/// </summary>
public sealed class MapCamera
{
    /// <summary>CSS pixels per world unit at zoom 0 (the XYZ tile size).</summary>
    public const double TileSizePx = 256.0;

    /// <summary>Zoom step that taps, the wheel, double-tap and the zoom
    /// buttons land on; pinch is free while the fingers move and snaps on
    /// release.</summary>
    public const double ZoomSnap = 0.5;

    /// <summary>Zoom change of one zoom-button press or double-tap.</summary>
    public const double ZoomDelta = 0.5;

    /// <summary>Follow offset the Leaflet chart uses (<c>followPan</c>): the
    /// boat 10 % of the viewport height above centre, so more chart lies
    /// ahead than astern.</summary>
    public const double DefaultFollowOffsetFraction = -0.1;

    /// <summary>Largest follow offset either way, as a fraction of the
    /// viewport height: the boat stays at least 5 % of the height inside
    /// the top or bottom edge.</summary>
    public const double MaxFollowOffsetFraction = 0.45;

    /// <summary><see cref="Settle"/> re-bases the centre once its X is
    /// further than this many worlds from 0.</summary>
    public const double RebaseThresholdWorlds = 2.0;

    private WorldPoint _center;
    private double _zoom;
    private double _bearingDeg;
    private long _settledVersion;
    private bool _followDisplaced;

    // Derived from _zoom and _bearingDeg; recomputed whenever either
    // changes so per-frame reads (export, hit tests) do no trigonometry.
    private double _scale;
    private double _sin;
    private double _cos;

    /// <summary>Creates a camera centred on the world, north-up.</summary>
    /// <param name="viewportWidth">Viewport width in CSS pixels; zero or
    /// negative creates a hidden camera (see the class remarks).</param>
    /// <param name="viewportHeight">Viewport height in CSS pixels.</param>
    /// <param name="devicePixelRatio">Device pixels per CSS pixel; zero or
    /// negative falls back to 1.</param>
    /// <param name="minZoom">Lowest zoom the camera allows.</param>
    /// <param name="maxZoom">Highest zoom; defaults to the Leaflet viewport
    /// cap so the overzoom band stays reachable.</param>
    /// <exception cref="ArgumentOutOfRangeException">A size or ratio is
    /// NaN or infinite, or <paramref name="minZoom"/> exceeds
    /// <paramref name="maxZoom"/>.</exception>
    public MapCamera(double viewportWidth, double viewportHeight, double devicePixelRatio = 1.0,
        double minZoom = 0.0, double maxZoom = ChartUpscale.MapMaxZoom)
    {
        if (!double.IsFinite(minZoom) || !double.IsFinite(maxZoom) || !(minZoom <= maxZoom))
            throw new ArgumentOutOfRangeException(nameof(minZoom), minZoom, "minZoom and maxZoom must be finite and minZoom must not exceed maxZoom");
        MinZoom = minZoom;
        MaxZoom = maxZoom;
        // Placeholder size for a camera created hidden; replaced by the
        // first positive SetViewport.
        ViewportWidth = 1;
        ViewportHeight = 1;
        DevicePixelRatio = 1;
        SetViewportCore(viewportWidth, viewportHeight, devicePixelRatio);
        _center = new WorldPoint(0.5, 0.5);
        SetZoomCore(minZoom);
        SetBearingCore(0);
        // A fresh camera has nothing settled yet, so the first Settle
        // always reports bounds.
        _settledVersion = -1;
    }

    /// <summary>Raised by <see cref="Settle"/> when the camera moved since
    /// the last settle: the debounced viewport report that replaces
    /// Leaflet's <c>moveend</c> (bounds-filtered layers, label placement).</summary>
    public event Action<GeoBounds>? BoundsChanged;

    /// <summary>Raised when a pan breaks follow mode, so the page can turn
    /// its Follow toggle off.</summary>
    public event Action? FollowDisengaged;

    /// <summary>Raised when <see cref="Follow"/> takes over the centre from
    /// a camera that was not following (or whose view a pan displaced).
    /// The <see cref="GestureRecognizer"/> stops any coast here, so
    /// inertia from an earlier fling cannot break the follow it just
    /// engaged.</summary>
    public event Action? FollowEngaged;

    /// <summary>Raised by <see cref="Settle"/> after the centre moved by
    /// whole worlds; the argument is the X shift applied (an integer
    /// number of worlds, subtracted from every X). Layers that placed
    /// geometry with <see cref="Projection.UnwrapNear"/> rebuild it.</summary>
    public event Action<double>? WorldRebased;

    public double MinZoom { get; }
    public double MaxZoom { get; }

    /// <summary>
    /// Whether a pan turns follow mode off (true) or only displaces the
    /// view until the next <see cref="Follow"/> update recentres it
    /// (false, the Leaflet chart's behaviour).
    /// Decided product behaviour (user decision 2026-12-20): a pan turns
    /// follow off, so the helm can look ahead without the next fix pulling
    /// the chart back.
    /// </summary>
    public bool PanBreaksFollow { get; set; } = true;

    /// <summary>World point at the viewport centre.</summary>
    public WorldPoint Center => _center;

    /// <summary>Fractional zoom, clamped to <see cref="MinZoom"/>..<see cref="MaxZoom"/>.</summary>
    public double Zoom => _zoom;

    /// <summary>True bearing pointing up on screen, degrees in [0, 360).</summary>
    public double BearingDeg => _bearingDeg;

    /// <summary>Last valid viewport width in CSS pixels (always &gt; 0).</summary>
    public double ViewportWidth { get; private set; }

    /// <summary>Last valid viewport height in CSS pixels (always &gt; 0).</summary>
    public double ViewportHeight { get; private set; }

    public double DevicePixelRatio { get; private set; }

    /// <summary>Bumped when <see cref="DevicePixelRatio"/> changes. Kept
    /// apart from <see cref="Version"/> (the picture's, which a ratio
    /// change leaves as it is): what depends on device pixels, such as
    /// rasterised icon and glyph atlases and label metrics, caches per this
    /// version instead.</summary>
    public long PixelRatioVersion { get; private set; }

    /// <summary>False while the host reports a zero or negative viewport
    /// size; nothing should be selected or drawn.</summary>
    public bool IsVisible { get; private set; }

    /// <summary>Follow target in world units, or null when not following.</summary>
    public WorldPoint? FollowTarget { get; private set; }

    /// <summary>Where the follow target sits relative to the viewport
    /// centre, as a fraction of the viewport height down the screen
    /// (negative is above centre), clamped to
    /// ±<see cref="MaxFollowOffsetFraction"/>.</summary>
    public double FollowOffsetFraction { get; private set; }

    /// <summary><see cref="FollowOffsetFraction"/> in CSS pixels for the
    /// current viewport (screen axes).</summary>
    public ScreenPoint FollowOffset => new(0, FollowOffsetFraction * ViewportHeight);

    public bool IsFollowing => FollowTarget.HasValue;

    /// <summary>Follow is wanted but has no target yet (<see cref="ArmFollow"/>):
    /// the first <see cref="Follow"/> takes it over, and a pan before that
    /// breaks it as it breaks follow.</summary>
    public bool IsFollowArmed { get; private set; }

    /// <summary>
    /// Wants follow before there is a target (follow on, no fix yet), so a
    /// pan in the meantime breaks it as it would break follow
    /// (<see cref="PanBreaksFollow"/>, <see cref="FollowDisengaged"/>) and the
    /// first fix does not pull the chart back. No-op while following.
    /// Changes nothing on screen.
    /// </summary>
    public void ArmFollow()
    {
        if (!FollowTarget.HasValue) IsFollowArmed = true;
    }

    /// <summary>True while following and the follow target owns the
    /// centre; false when a pan displaced the view
    /// (<see cref="PanBreaksFollow"/> off) until the next
    /// <see cref="Follow"/>.</summary>
    public bool FollowOwnsCenter => FollowTarget.HasValue && !_followDisplaced;

    /// <summary>Monotonic counter bumped once per mutation that changed
    /// the picture; consumers cache per version (see the class remarks).</summary>
    public long Version { get; private set; }

    /// <summary>CSS pixels per world unit at the current zoom.</summary>
    public double Scale => _scale;

    /// <summary>Viewport centre in screen coordinates.</summary>
    public ScreenPoint ViewportCenter => new(ViewportWidth / 2.0, ViewportHeight / 2.0);

    /// <summary>The screen point every zoom and turn pivots on while following.</summary>
    public ScreenPoint FollowAnchor => ViewportCenter + FollowOffset;

    /// <summary>Rounds a zoom to the nearest <see cref="ZoomSnap"/> step,
    /// halves rounding up as JavaScript's <c>Math.round</c> does (17.25
    /// gives 17.5, 17.24 gives 17.0).</summary>
    public static double SnapZoom(double zoom) => Math.Floor(zoom / ZoomSnap + 0.5) * ZoomSnap;

    /// <summary>
    /// The zoom step this camera's gestures land on: the wheel, the end of
    /// a pinch and a double-tap (which also zooms by one step). Defaults to
    /// <see cref="ZoomSnap"/>; a map whose Leaflet counterpart uses whole
    /// levels (the History map) sets 1 so its tiles are never resampled.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Not positive or not finite.</exception>
    public double ZoomStep
    {
        get => _zoomStep;
        set
        {
            if (!double.IsFinite(value) || value <= 0) throw new ArgumentOutOfRangeException(nameof(value), value, "the zoom step must be a positive, finite number");
            _zoomStep = value;
        }
    }

    private double _zoomStep = ZoomSnap;

    /// <summary>Rounds a zoom to the nearest <see cref="ZoomStep"/>, halves
    /// rounding up as JavaScript's <c>Math.round</c> does.</summary>
    public double Snap(double zoom) => Math.Floor(zoom / _zoomStep + 0.5) * _zoomStep;

    /// <summary>Resizes the viewport. The centre stays put (or the follow
    /// target moves to the resized anchor). A zero or negative size hides
    /// the camera and keeps the last valid size.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A value is NaN or infinite.</exception>
    public void SetViewport(double width, double height, double devicePixelRatio)
    {
        var before = Capture();
        SetViewportCore(width, height, devicePixelRatio);
        if (FollowOwnsCenter) _center = CenterForAnchor(FollowTarget!.Value, FollowAnchor);
        Commit(before);
    }

    /// <summary>Moves the camera without animation. Null arguments keep
    /// the current value. Does not touch follow mode: while the follow
    /// target owns the centre, the centre argument is ignored.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A given value is NaN
    /// or infinite.</exception>
    public void JumpTo(WorldPoint? center = null, double? zoom = null, double? bearingDeg = null)
    {
        if (center is { } cc && (!double.IsFinite(cc.X) || !double.IsFinite(cc.Y)))
            throw new ArgumentOutOfRangeException(nameof(center), cc, "centre must be finite");
        if (zoom is { } zz && !double.IsFinite(zz))
            throw new ArgumentOutOfRangeException(nameof(zoom), zz, "zoom must be finite");
        double bearing = bearingDeg is { } b ? NormalizeBearing(b) : _bearingDeg;
        var before = Capture();
        if (zoom is { } z) SetZoomCore(ClampZoom(z));
        SetBearingCore(bearing);
        if (FollowOwnsCenter) _center = CenterForAnchor(FollowTarget!.Value, FollowAnchor);
        else if (center is { } c) _center = ClampCenter(c);
        Commit(before);
    }

    /// <summary>Sets the bearing. While following the turn pivots on the
    /// follow anchor, otherwise on the viewport centre.</summary>
    public void SetBearing(double bearingDeg)
    {
        double bearing = NormalizeBearing(bearingDeg);
        var before = Capture();
        SetBearingCore(bearing);
        if (FollowOwnsCenter) _center = CenterForAnchor(FollowTarget!.Value, FollowAnchor);
        Commit(before);
    }

    /// <summary>
    /// Moves the map content by a screen vector, as a finger drag does:
    /// the world point under screen point <c>p</c> ends up under
    /// <c>p + (dx, dy)</c>. Breaks follow mode (<see cref="PanBreaksFollow"/>).
    /// </summary>
    public void PanByScreen(double dx, double dy)
    {
        if (dx == 0 && dy == 0) return;
        if (!double.IsFinite(dx) || !double.IsFinite(dy)) throw new ArgumentOutOfRangeException(nameof(dx), "pan delta must be finite");
        var before = Capture();
        bool disengage = (FollowTarget.HasValue || IsFollowArmed) && PanBreaksFollow;
        if (disengage)
        {
            FollowTarget = null;
            IsFollowArmed = false;
        }
        else if (FollowTarget.HasValue) _followDisplaced = true;
        var v = ScreenVectorToWorld(dx, dy);
        _center = ClampCenter(_center - v);
        Commit(before);
        if (disengage) FollowDisengaged?.Invoke();
    }

    /// <summary>
    /// Changes the zoom keeping the world point under <paramref name="pivot"/>
    /// fixed on screen. While the follow target owns the centre the pivot
    /// is the <see cref="FollowAnchor"/> instead, so the boat stays put.
    /// A zoom that clamps to the current value changes nothing (no
    /// <see cref="Version"/> bump, no bounds report).
    /// </summary>
    public void ZoomAround(ScreenPoint pivot, double zoom)
    {
        if (!double.IsFinite(zoom)) throw new ArgumentOutOfRangeException(nameof(zoom), zoom, "zoom must be finite");
        double newZoom = ClampZoom(zoom);
        if (newZoom == _zoom) return;
        var before = Capture();
        if (FollowOwnsCenter)
        {
            SetZoomCore(newZoom);
            _center = CenterForAnchor(FollowTarget!.Value, FollowAnchor);
        }
        else
        {
            var world = ScreenToWorld(pivot);
            SetZoomCore(newZoom);
            _center = ClampCenter(CenterForAnchor(world, pivot));
        }
        Commit(before);
    }

    /// <summary>
    /// Sets the zoom and places <paramref name="world"/> under
    /// <paramref name="screen"/> in one change: the pinch's path, which
    /// measures from the gesture start. While the follow target owns the
    /// centre it zooms about the anchor instead.
    /// </summary>
    public void ZoomPlacing(double zoom, WorldPoint world, ScreenPoint screen)
    {
        if (!double.IsFinite(zoom)) throw new ArgumentOutOfRangeException(nameof(zoom), zoom, "zoom must be finite");
        if (FollowOwnsCenter)
        {
            ZoomAround(FollowAnchor, zoom);
            return;
        }
        double newZoom = ClampZoom(zoom);
        var before = Capture();
        SetZoomCore(newZoom);
        _center = ClampCenter(CenterForAnchor(world, screen));
        if (_center == before.Center && _zoom == before.Zoom) return;
        if (FollowTarget.HasValue && _center != before.Center)
        {
            if (PanBreaksFollow)
            {
                FollowTarget = null;
                Commit(before);
                FollowDisengaged?.Invoke();
                return;
            }
            _followDisplaced = true;
        }
        Commit(before);
    }

    /// <summary>Changes the zoom about the viewport centre (or the follow
    /// anchor); the zoom buttons' path.</summary>
    public void SetZoom(double zoom) => ZoomAround(ViewportCenter, zoom);

    /// <summary>
    /// Sets the centre and zoom in one change: a programmatic move such as
    /// one step of a pan, fit or fly animation. While following, a centre
    /// other than the one the follow target gives at that zoom is a pan:
    /// it breaks follow (<see cref="PanBreaksFollow"/>, raising
    /// <see cref="FollowDisengaged"/>) or displaces the view. A move that
    /// leaves the follow target where it is (a zoom about the anchor) keeps
    /// follow.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A value is NaN or infinite.</exception>
    public void MoveTo(WorldPoint center, double zoom)
    {
        if (!double.IsFinite(center.X) || !double.IsFinite(center.Y))
            throw new ArgumentOutOfRangeException(nameof(center), center, "centre must be finite");
        if (!double.IsFinite(zoom)) throw new ArgumentOutOfRangeException(nameof(zoom), zoom, "zoom must be finite");
        var before = Capture();
        SetZoomCore(ClampZoom(zoom));
        var c = ClampCenter(center);
        bool disengage = false;
        if (FollowTarget is { } target && !(FollowOwnsCenter && c == CenterForAnchor(target, FollowAnchor)))
        {
            if (PanBreaksFollow)
            {
                FollowTarget = null;
                _followDisplaced = false;
                disengage = true;
            }
            else _followDisplaced = true;
        }
        else if (IsFollowArmed && PanBreaksFollow && c != before.Center)
        {
            IsFollowArmed = false;
            disengage = true;
        }
        _center = c;
        Commit(before);
        if (disengage) FollowDisengaged?.Invoke();
    }

    /// <summary>
    /// Enters follow mode (or moves the target while already in it): the
    /// target is placed at the viewport centre plus
    /// <paramref name="offsetFraction"/> of the viewport height down the
    /// screen (clamped to ±<see cref="MaxFollowOffsetFraction"/>).
    /// Example: <see cref="DefaultFollowOffsetFraction"/> puts the boat
    /// 10 % of the height above centre, as the Leaflet chart does.
    /// </summary>
    public void Follow(WorldPoint target, double offsetFraction = DefaultFollowOffsetFraction)
    {
        if (!double.IsFinite(target.X) || !double.IsFinite(target.Y)) throw new ArgumentOutOfRangeException(nameof(target), "follow target must be finite");
        if (!double.IsFinite(offsetFraction)) throw new ArgumentOutOfRangeException(nameof(offsetFraction), offsetFraction, "follow offset must be finite");
        bool engaging = !FollowOwnsCenter;
        var before = Capture();
        // Keep the target continuous with the camera across the antimeridian.
        var unwrapped = new WorldPoint(Projection.UnwrapNear(target.X, _center.X), Math.Clamp(target.Y, 0.0, 1.0));
        FollowTarget = unwrapped;
        IsFollowArmed = false;
        FollowOffsetFraction = Math.Clamp(offsetFraction, -MaxFollowOffsetFraction, MaxFollowOffsetFraction);
        _followDisplaced = false;
        _center = CenterForAnchor(unwrapped, FollowAnchor);
        Commit(before);
        if (engaging) FollowEngaged?.Invoke();
    }

    /// <summary>Leaves follow mode without moving the camera. Does not
    /// raise <see cref="FollowDisengaged"/>: the caller asked for it.</summary>
    public void StopFollowing()
    {
        IsFollowArmed = false;
        if (FollowTarget is null) return;
        var before = Capture();
        FollowTarget = null;
        _followDisplaced = false;
        Commit(before);
    }

    /// <summary>Raises <see cref="BoundsChanged"/> now with the current
    /// bounds, changed or not, and counts as a settle: after an engine reset
    /// the bounds-filtered layers rebuild from nothing and need the bounds
    /// at once, not at the next interaction's end. Does not re-base the
    /// world copy (<see cref="Settle"/> does that).</summary>
    public void ReportBounds()
    {
        _settledVersion = Version;
        BoundsChanged?.Invoke(VisibleBounds());
    }

    /// <summary>
    /// Raises <see cref="BoundsChanged"/> if the camera changed since the
    /// last settle. Called when gestures, inertia and animations go idle.
    /// First re-bases a centre more than <see cref="RebaseThresholdWorlds"/>
    /// worlds out (<see cref="WorldRebased"/>).
    /// </summary>
    public void Settle()
    {
        if (Math.Abs(_center.X) > RebaseThresholdWorlds)
        {
            var before = Capture();
            double shift = Math.Floor(_center.X);
            _center = new WorldPoint(_center.X - shift, _center.Y);
            if (FollowTarget is { } t) FollowTarget = new WorldPoint(t.X - shift, t.Y);
            Commit(before);
            WorldRebased?.Invoke(shift);
        }
        if (_settledVersion == Version) return;
        _settledVersion = Version;
        BoundsChanged?.Invoke(VisibleBounds());
    }

    /// <summary>Projects a world point to screen pixels. Pure affine
    /// transform: no world-copy unwrapping (see the class remarks).</summary>
    public ScreenPoint WorldToScreen(WorldPoint p)
    {
        double vx = (p.X - _center.X) * _scale;
        double vy = (p.Y - _center.Y) * _scale;
        // Rotate by -bearing in the y-down frame.
        double sx = vx * _cos + vy * _sin;
        double sy = -vx * _sin + vy * _cos;
        return new ScreenPoint(ViewportWidth / 2.0 + sx, ViewportHeight / 2.0 + sy);
    }

    /// <summary>Inverse of <see cref="WorldToScreen"/>.</summary>
    public WorldPoint ScreenToWorld(ScreenPoint p)
    {
        var v = ScreenVectorToWorld(p.X - ViewportWidth / 2.0, p.Y - ViewportHeight / 2.0);
        return _center + v;
    }

    /// <summary>
    /// Smallest lat/lon box containing the rotated viewport. Longitudes are
    /// continuous across the antimeridian (West 170, East 190 rather than
    /// a wrapped East -170), shifted by whole turns so the centre's
    /// longitude lies in [-180, 180). Latitudes clamp to the Mercator edge.
    /// </summary>
    public GeoBounds VisibleBounds()
    {
        var tl = ScreenToWorld(new ScreenPoint(0, 0));
        var tr = ScreenToWorld(new ScreenPoint(ViewportWidth, 0));
        var br = ScreenToWorld(new ScreenPoint(ViewportWidth, ViewportHeight));
        var bl = ScreenToWorld(new ScreenPoint(0, ViewportHeight));
        double minX = Math.Min(Math.Min(tl.X, tr.X), Math.Min(br.X, bl.X));
        double maxX = Math.Max(Math.Max(tl.X, tr.X), Math.Max(br.X, bl.X));
        double minY = Math.Min(Math.Min(tl.Y, tr.Y), Math.Min(br.Y, bl.Y));
        double maxY = Math.Max(Math.Max(tl.Y, tr.Y), Math.Max(br.Y, bl.Y));
        // Shift whole worlds so the centre's X falls in [0, 1).
        double shift = Math.Floor(_center.X);
        var (north, west) = Projection.ToLatLon(new WorldPoint(minX - shift, minY));
        var (south, east) = Projection.ToLatLon(new WorldPoint(maxX - shift, maxY));
        return new GeoBounds(south, west, north, east);
    }

    /// <summary>
    /// The lat/lon box around the circle that holds the viewport at every
    /// bearing (its half-diagonal about the centre): what a turning chart
    /// may show, so it stays valid while course-up or head-up turns. It is
    /// the area the Leaflet chart's oversized, rotated container covers.
    /// Longitudes as <see cref="VisibleBounds"/>.
    /// </summary>
    public GeoBounds CircumscribedBounds()
    {
        double r = Math.Sqrt(ViewportWidth * ViewportWidth + ViewportHeight * ViewportHeight) / 2.0 / _scale;
        double shift = Math.Floor(_center.X);
        var (north, west) = Projection.ToLatLon(new WorldPoint(_center.X - r - shift, _center.Y - r));
        var (south, east) = Projection.ToLatLon(new WorldPoint(_center.X + r - shift, _center.Y + r));
        return new GeoBounds(south, west, north, east);
    }

    /// <summary>
    /// Writes the per-frame camera state (<see cref="CameraExport"/>
    /// layout) into <paramref name="destination"/>. Allocation free; the
    /// bridge sends these doubles and the renderer builds each batch's
    /// matrix in float64.
    /// </summary>
    public void WriteExport(Span<double> destination)
    {
        if (destination.Length < CameraExport.Length) throw new ArgumentException($"destination needs {CameraExport.Length} doubles", nameof(destination));
        destination[CameraExport.CenterX] = _center.X;
        destination[CameraExport.CenterY] = _center.Y;
        destination[CameraExport.Scale] = _scale;
        destination[CameraExport.Sin] = _sin;
        destination[CameraExport.Cos] = _cos;
        destination[CameraExport.ViewportWidth] = ViewportWidth;
        destination[CameraExport.ViewportHeight] = ViewportHeight;
    }

    /// <summary>
    /// Writes the world-to-clip matrix (column-major 4x4, WebGL
    /// convention) for vertices stored relative to <paramref name="origin"/>,
    /// in double precision. Clip X runs -1 (left) to 1 (right), clip Y -1
    /// (bottom) to 1 (top).
    /// </summary>
    /// <remarks>
    /// <para>Nothing in the engine sends this: the renderer builds the
    /// same matrix itself from <see cref="WriteExport"/> (formula in
    /// <see cref="CameraExport"/>), subtracting <c>origin - center</c> in
    /// float64 and only then narrowing to float32. This method is the
    /// oracle for that: the C# tests check the formula against it, and the
    /// JS parity test feeds the renderer the same exports and origins and
    /// compares its matrices with these, element by element before
    /// narrowing: <c>|js - cs| &lt;= 1e-12 * max(1, |cs|)</c>.</para>
    /// <para>Why relative origins: an absolute world coordinate in a float
    /// carries ~6e-8 world units of resolution, several pixels at zoom 18,
    /// so every batch stores positions relative to an origin near its
    /// geometry (a tile's corner, a track's first point).</para>
    /// </remarks>
    public void WriteWorldToClip(Span<double> destination, WorldPoint origin)
    {
        if (destination.Length < 16) throw new ArgumentException("destination needs 16 doubles", nameof(destination));
        // Screen = A * v + T with v = vertex (relative to origin):
        //   sx = W/2 + s*( cos*(vx+ox) + sin*(vy+oy))
        //   sy = H/2 + s*(-sin*(vx+ox) + cos*(vy+oy))
        // where (ox, oy) = origin - center. Clip = (2 sx / W - 1, 1 - 2 sy / H).
        double ox = origin.X - _center.X;
        double oy = origin.Y - _center.Y;
        double kx = 2.0 / ViewportWidth;
        double ky = 2.0 / ViewportHeight;
        double a = kx * _scale * _cos;    // d clipX / d vx
        double c = kx * _scale * _sin;    // d clipX / d vy
        double b = ky * _scale * _sin;    // d clipY / d vx
        double d = -ky * _scale * _cos;   // d clipY / d vy
        destination.Clear();
        destination[0] = a;
        destination[1] = b;
        destination[4] = c;
        destination[5] = d;
        destination[10] = 1;
        destination[12] = a * ox + c * oy;
        destination[13] = b * ox + d * oy;
        destination[15] = 1;
    }

    private void SetViewportCore(double width, double height, double dpr)
    {
        if (!double.IsFinite(width)) throw new ArgumentOutOfRangeException(nameof(width), width, "viewport width must be finite");
        if (!double.IsFinite(height)) throw new ArgumentOutOfRangeException(nameof(height), height, "viewport height must be finite");
        if (!double.IsFinite(dpr)) throw new ArgumentOutOfRangeException(nameof(dpr), dpr, "device pixel ratio must be finite");
        if (dpr > 0 && dpr != DevicePixelRatio)
        {
            DevicePixelRatio = dpr;
            PixelRatioVersion++;
        }
        if (width > 0 && height > 0)
        {
            ViewportWidth = width;
            ViewportHeight = height;
            IsVisible = true;
        }
        else
        {
            IsVisible = false;
        }
    }

    private void SetZoomCore(double zoom)
    {
        _zoom = zoom;
        _scale = TileSizePx * Math.Pow(2.0, zoom);
    }

    private void SetBearingCore(double bearingDeg)
    {
        _bearingDeg = bearingDeg;
        (_sin, _cos) = Math.SinCos(bearingDeg * GeoMath.DegToRad);
    }

    // Screen vector (CSS px) to world vector: inverse of the rotation by
    // -bearing, divided by the scale.
    private WorldPoint ScreenVectorToWorld(double sx, double sy)
    {
        double vx = sx * _cos - sy * _sin;
        double vy = sx * _sin + sy * _cos;
        return new WorldPoint(vx / _scale, vy / _scale);
    }

    // Centre that puts world point `world` at screen point `screen`.
    private WorldPoint CenterForAnchor(WorldPoint world, ScreenPoint screen)
    {
        var v = ScreenVectorToWorld(screen.X - ViewportWidth / 2.0, screen.Y - ViewportHeight / 2.0);
        return world - v;
    }

    private double ClampZoom(double zoom) => Math.Clamp(zoom, MinZoom, MaxZoom);

    private static WorldPoint ClampCenter(WorldPoint c) => new(c.X, Math.Clamp(c.Y, 0.0, 1.0));

    /// <summary>Wraps a bearing into [0, 360).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not finite.</exception>
    public static double NormalizeBearing(double deg)
    {
        if (!double.IsFinite(deg)) throw new ArgumentOutOfRangeException(nameof(deg), deg, "bearing must be finite");
        double b = deg % 360.0;
        if (b < 0) b += 360.0;
        // -1e-15 % 360 + 360 rounds to exactly 360.
        return b >= 360.0 ? 0.0 : b;
    }

    // The picture (see the class remarks on change detection). The
    // derived scale and sine / cosine follow zoom and bearing.
    private readonly record struct State(
        WorldPoint Center, double Zoom, double BearingDeg,
        double ViewportWidth, double ViewportHeight, bool IsVisible);

    private State Capture() => new(_center, _zoom, _bearingDeg, ViewportWidth, ViewportHeight, IsVisible);

    // Bumps Version when the mutation changed the picture.
    private void Commit(in State before)
    {
        if (Capture() != before) Version++;
    }
}
