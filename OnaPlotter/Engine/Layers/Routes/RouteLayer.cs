using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Routes;

/// <summary>
/// The routes on the chart (<see cref="IRouteLayer"/>): the saved routes
/// (<see cref="SavedRoutes"/>), the active route (<see cref="ActiveRoute"/>)
/// and the next waypoint's label.
///
/// <para><b>State.</b> Everything drawn is the layer's own, so a context
/// restore re-uploads it, and the page's re-push after a reset (the same
/// routes, the same active route and labels) finds it as it is. While the
/// active route is drawn the course line's own destination marker is off
/// (<see cref="OwnShipLayer.SetCourseMarkerSuppressed"/>); while it is being
/// edited (<see cref="SetActiveOverlayHiddenAsync"/>) neither it nor the
/// course line shows, and a push meanwhile is dropped: the page draws it
/// again after lifting that.</para>
///
/// <para><b>Bad data.</b> A route with a point that is missing or no position
/// is not drawn at all, an older drawing of it goes, and the helm and the log
/// are told, once until it can be drawn or is taken off: with the point left
/// out it would show a leg nobody planned. An active route of fewer than two
/// points is only logged: there is no leg to miss.</para>
///
/// <para><b>Taps.</b> A tap on a waypoint of the active route other than the
/// next asks the page to skip to it
/// (<see cref="IMapPageCallbacks.JumpToRouteWaypoint"/>), once per double
/// tap, and not while an edit is on or for a course without a route resource.
/// Taps on the lines are the popups' (<see cref="RoutePopups"/>).</para>
///
/// <para><b>Label.</b> The next waypoint's label
/// (<see cref="LabelLook.RouteWaypoint"/>) is an
/// <see cref="LabelPriority.OwnShip"/> candidate right of it, in the world
/// copy the route is drawn in. A new waypoint or route is a new key, and the
/// old one's label goes in the same frame. Its text is built when the
/// labels, the waypoint or the viewport's size change.</para>
///
/// <para>A frame that changes nothing writes and allocates nothing.</para>
/// </summary>
public sealed class RouteLayer : IRouteLayer, ILabelSource, IPlacedLabelStyle, IHitSource, IFrameStage, IDisposable
{
    /// <summary>Draw order of the label in <see cref="SceneSlot.Labels"/>.</summary>
    public const int LabelOrder = 60;

    /// <summary>The label's left edge right of the next waypoint, CSS
    /// px.</summary>
    public const float LabelOffsetPx = 20;

    /// <summary>The saved routes' colour, the routes' amber.</summary>
    public const string RouteToken = "var(--ann-route, #e09f3e)";

    /// <summary>The fill of a passed waypoint's dot, a fixed slate.</summary>
    public const string PassedToken = "#64748b";

    // The label's point text is at most 160 px and 30 % of the viewport
    // wide, taken as characters of the 11 px label font.
    private const double PointTextMaxPx = 160;
    private const double PointTextViewportShare = 0.3;
    private const double PointCharPx = 6;

    // What a route that cannot be drawn is called.
    private const string SavedRoute = "saved route";
    private const string TheActiveRoute = "active route";

    // A compact chart (app.css: @container map (max-width: 719px) or
    // (max-height: 440px)) leaves the forecast out of the label.
    private const double CompactMaxWidthPx = 719;
    private const double CompactMaxHeightPx = 440;

    private readonly GlEngineHost _host;
    private readonly ThemeColors _colors;
    private readonly OwnShipLayer _ownShip;
    private readonly IEditSessionState _edits;
    private readonly ILogger _logger;
    private readonly Action<string> _notify;
    private readonly PageCalls _calls;
    private readonly SavedRoutes _saved;
    private readonly ActiveRoute _active;
    private readonly PlacedLabelBatch _label;
    private readonly LabelStage _labelStage;
    private readonly CameraOrigin _origin = new();
    private readonly Action<GestureEvent> _onGesture;

    // What is due is marked done after it was done: a frame that fails is
    // run again.
    private long _cameraVersion = -1;
    private long _atlasVersion = -1;
    private bool _savedDirty, _activeDirty, _labelDirty;

    private RouteWaypointLabel?[] _labels = [];
    private readonly LabelCandidate[] _candidate = new LabelCandidate[1];
    private int _candidateCount;
    private long _labelVersion;
    private long _labelKey;
    private double _viewportWidth = -1, _viewportHeight = -1;

    private bool _overlayHidden;

    // What was last reported as not drawn, so it is said once: the saved
    // routes with a bad point, and the active route as it came last.
    private readonly HashSet<string> _undrawable = [];
    private (string Id, bool Invalid)? _activeUndrawn;
    private bool _disposed;

    /// <param name="host">The chart's engine, which places labels.</param>
    /// <param name="glyphs">The label atlas attached to it.</param>
    /// <param name="ownShip">The course line, which gives its marker up to the
    /// active route and hides with it.</param>
    /// <param name="page">Who is asked to skip to a waypoint.</param>
    /// <param name="edits">The edit in progress, which owns the presses.</param>
    /// <param name="logger">Where a route that cannot be drawn is reported.</param>
    /// <param name="notify">Tells the helm that a route cannot be drawn.</param>
    /// <exception cref="InvalidOperationException">The host places no labels.</exception>
    public RouteLayer(GlEngineHost host, GlyphAtlas glyphs, OwnShipLayer ownShip, IMapPageCallbacks page,
        IEditSessionState edits, ILogger logger, Action<string> notify)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _ownShip = ownShip ?? throw new ArgumentNullException(nameof(ownShip));
        _edits = edits ?? throw new ArgumentNullException(nameof(edits));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _notify = notify ?? throw new ArgumentNullException(nameof(notify));
        _calls = new PageCalls(page, logger);
        _saved = new SavedRoutes(host.Scene);
        _active = new ActiveRoute(host);
        _colors = new ThemeColors(host, OnColors, RouteToken, OwnShipColors.BearingToken, PassedToken);
        _active.SetColors(Bearing, _colors[2]);
        // The placer never moves an OwnShip label, so it has no leader.
        _label = new PlacedLabelBatch(host, glyphs, this, LabelOrder, leaderWidthPx: 0, Rgba.Transparent, this);
        _labelStage = new LabelStage(this);

        host.AddLabelSource(this);
        host.AddStage(FramePhase.Layers, this);
        host.AddStage(FramePhase.Labels, _labelStage);
        host.AddHitSource(this);
        _onGesture = OnGesture;
        host.Gesture += _onGesture;
    }

    /// <summary>The batches and state (tests).</summary>
    internal SavedRoutes Saved => _saved;
    internal ActiveRoute Active => _active;
    internal PlacedLabelBatch Label => _label;
    internal PageCalls Calls => _calls;

    long ILabelSource.LabelVersion => _labelVersion;

    ReadOnlySpan<LabelCandidate> ILabelSource.LabelCandidates => _candidate.AsSpan(0, _candidateCount);

    int ILabelSource.DangerCount => 0;

    // --- IRouteLayer: saved routes -----------------------------------------------------------

    /// <summary>Draws a saved route, or draws the one held under the id anew:
    /// an open popup stays and shows it as it is now.</summary>
    public Task UpdateRouteAsync(string id, string? name, double[][] coords, double totalNm, string?[]? pointLabels)
    {
        if (_disposed || string.IsNullOrEmpty(id)) return Task.CompletedTask;
        var shape = _saved.Put(id, name, coords, totalNm, pointLabels, out bool described);
        if (shape != RouteShapeResult.Invalid) _undrawable.Remove(id);
        else if (_undrawable.Add(id)) ReportInvalid(SavedRoute, id, name);
        if (shape != RouteShapeResult.Unchanged) _savedDirty = true;
        // A frame also refreshes the open popup and tooltip.
        if (_savedDirty || described) _host.RequestFrame();
        return Task.CompletedTask;
    }

    public Task RemoveRouteAsync(string id)
    {
        if (_disposed || string.IsNullOrEmpty(id)) return Task.CompletedTask;
        _undrawable.Remove(id);
        if (!_saved.Remove(id)) return Task.CompletedTask;
        _savedDirty = true;
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    // --- IRouteLayer: the active route -------------------------------------------------------

    public Task SetActiveRouteAsync(double[][] coords, int wpIndex, string routeId, string routeName, double totalNm, bool stopping)
    {
        if (_disposed) return Task.CompletedTask;
        if (_overlayHidden)
        {
            _logger.LogWarning("[map] the active route is not drawn: its overlay is hidden for an edit");
            return Task.CompletedTask;
        }
        var change = _active.Set(coords, wpIndex, routeId, routeName, totalNm, stopping);
        ReportActive(routeId ?? "", routeName, (change & ActiveRoute.Change.Invalid) != 0);
        if ((change & ActiveRoute.Change.Next) != 0) _labelKey++;
        if ((change & (ActiveRoute.Change.Drawing | ActiveRoute.Change.Next)) != 0) ActiveChanged();
        // An open popup says it.
        else if ((change & ActiveRoute.Change.Text) != 0) _host.RequestFrame();
        return Task.CompletedTask;
    }

    /// <summary>Takes the active route off the chart, its waypoint labels
    /// with it.</summary>
    public Task ClearActiveRouteAsync()
    {
        if (_disposed) return Task.CompletedTask;
        _labels = [];
        _activeUndrawn = null;
        if (_active.Remove()) ActiveChanged();
        return Task.CompletedTask;
    }

    /// <summary>What each waypoint is and its forecast; they stay across
    /// redraws of the route, until <see cref="ClearActiveRouteAsync"/>.</summary>
    public Task SetActiveRouteWaypointLabelsAsync(RouteWaypointLabel?[] labels)
    {
        if (_disposed) return Task.CompletedTask;
        labels ??= [];
        if (labels.AsSpan().SequenceEqual(_labels)) return Task.CompletedTask;
        _labels = labels;
        _labelDirty = true;
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    /// <summary>Takes the active route and the course line off the chart
    /// while the route is edited, and keeps them off; lifting it draws
    /// neither, the page's next pushes do.</summary>
    public Task SetActiveOverlayHiddenAsync(bool hidden)
    {
        if (_disposed) return Task.CompletedTask;
        _overlayHidden = hidden;
        _ownShip.SetCourseOverlayHidden(hidden);
        if (hidden && _active.Remove()) ActiveChanged();
        return Task.CompletedTask;
    }

    public Task SetActiveRouteStoppingAsync(bool stopping)
    {
        if (_disposed || !_active.SetStopping(stopping)) return Task.CompletedTask;
        _activeDirty = true;
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    private void ActiveChanged()
    {
        _ownShip.SetCourseMarkerSuppressed(_active.IsDrawn);
        _activeDirty = _labelDirty = true;
        _host.RequestFrame();
    }

    // Says why the active route is not drawn, once while that stays so.
    private void ReportActive(string id, string? name, bool invalid)
    {
        if (_active.IsDrawn)
        {
            _activeUndrawn = null;
            return;
        }
        if (_activeUndrawn == (id, invalid)) return;
        _activeUndrawn = (id, invalid);
        if (invalid) ReportInvalid(TheActiveRoute, id, name);
        else _logger.LogInformation("[map] the active route {Id} is not drawn: it has fewer than two points", id);
    }

    private void ReportInvalid(string what, string id, string? name)
    {
        _logger.LogWarning("[map] the {What} {Id} is not drawn: a waypoint is missing or has no valid position", what, id);
        string called = string.IsNullOrEmpty(name) ? id : name;
        _notify($"The {what}{(called.Length > 0 ? " " : "")}{called} is not shown: a waypoint is missing or has no valid position");
    }

    // --- Popups and tooltips -----------------------------------------------------------------

    /// <summary>The route whose line, or saved vertex, a hit landed on.</summary>
    internal bool TryResolveRoute(in HitResult hit, out string id, out bool active)
    {
        active = _active.IsLine(hit);
        id = _active.RouteId;
        if (active) return true;
        if (!_saved.TryResolve(hit, out var route, out _)) return false;
        id = route.Id;
        return true;
    }

    /// <summary>What the route's popup says now; false once it is not drawn
    /// (any more), or not as the active or the saved one.
    /// <paramref name="centerX"/> is <see cref="RouteShape.DrawnCenterX"/>.</summary>
    internal bool TryGetRoute(string id, bool active, out RouteInfo info, out double centerX)
    {
        info = default;
        centerX = 0;
        if (active)
        {
            if (!_active.IsDrawn || !string.Equals(_active.RouteId, id, StringComparison.Ordinal)) return false;
            info = new RouteInfo(_active.Name, _active.Shape.Count, _active.TotalNm);
            centerX = _active.Shape.DrawnCenterX;
            return true;
        }
        if (!_saved.TryGet(id, out var route)) return false;
        info = new RouteInfo(route.Name, route.Shape.Count, route.TotalNm);
        centerX = route.Shape.DrawnCenterX;
        return true;
    }

    /// <summary>The saved vertex a hit landed on.</summary>
    internal bool TryResolveVertex(in HitResult hit, out SavedRoutes.Route route, out int index) =>
        _saved.TryResolve(hit, out route, out index) && index >= 0;

    /// <summary>Whether <paramref name="route"/> is still the one drawn under
    /// its id.</summary>
    internal bool Holds(SavedRoutes.Route route) => _saved.TryGet(route.Id, out var now) && ReferenceEquals(now, route);

    /// <summary>The active route's waypoint a hit landed on.</summary>
    internal bool TryResolveWaypoint(in HitResult hit, out int index) => _active.TryWaypoint(hit, out index);

    /// <summary>Where the active route's waypoint under a hit is, to the
    /// digit; null when the hit is none.</summary>
    internal (double Lat, double Lon)? WaypointPosition(HitResult hit)
    {
        if (!TryResolveWaypoint(hit, out int index)) return null;
        var (lat, lon) = _active.Shape.Geo(index);
        // Normalizing rounds, so only what needs it.
        return (lat, Math.Abs(lon) <= 180 ? lon : Projection.NormalizeLongitude(lon));
    }

    /// <summary>The active route's waypoint: where it is drawn, what its label
    /// says and whether it is the next.</summary>
    internal bool TryGetWaypoint(string routeId, int index, out WorldPoint world, out RouteWaypointLabel? label, out bool isNext)
    {
        world = default;
        label = null;
        isNext = index == _active.Next;
        if (!_active.IsDrawn || index >= _active.Shape.Count
            || !string.Equals(_active.RouteId, routeId, StringComparison.Ordinal)) return false;
        world = _active.Shape.Drawn(index);
        label = LabelOf(index);
        return true;
    }

    internal string ActiveRouteId => _active.RouteId;

    private RouteWaypointLabel? LabelOf(int index) => index < _labels.Length ? _labels[index] : null;

    // --- Taps --------------------------------------------------------------------------------

    private void OnGesture(GestureEvent e)
    {
        if (e.Kind != GestureKind.Tap || e.SecondTap || !_active.IsDrawn || _active.RouteId.Length == 0
            || _edits.IsActive) return;
        var hit = _host.HitTest(e.Position, e.Pointer);
        if (!_active.TryWaypoint(hit, out int index) || index == _active.Next) return;
        _calls.Post(static (page, at) => page.JumpToRouteWaypoint(at.RouteId, at.Index), (_active.RouteId, Index: index),
            "skip to a route waypoint");
    }

    /// <summary>The active route's waypoints and the routes' lines.</summary>
    public void Test(HitTester tester)
    {
        // The camera may have moved, or a route changed, since the last frame.
        Place();
        _active.Test(tester);
        _saved.Test(tester);
    }

    // --- Frame -------------------------------------------------------------------------------

    // Takes the camera, and the world copy each route is drawn and hit in
    // for it; what that changes is marked to be written.
    private void Place()
    {
        var camera = _host.Camera;
        bool cameraChanged = camera.Version != _cameraVersion;
        if (cameraChanged)
        {
            if (_origin.Update(camera)) _savedDirty = _activeDirty = true;
            if (camera.ViewportWidth != _viewportWidth || camera.ViewportHeight != _viewportHeight)
            {
                _viewportWidth = camera.ViewportWidth;
                _viewportHeight = camera.ViewportHeight;
                _labelDirty = true;
            }
        }
        if (cameraChanged || _savedDirty) _savedDirty |= _saved.Place(camera);
        // The label goes to the other copy with its waypoint.
        if ((cameraChanged || _activeDirty) && _active.Shape.Place(camera)) _activeDirty = _labelDirty = true;
        _cameraVersion = camera.Version;
    }

    // The Layers phase.
    void IFrameStage.Run(double t)
    {
        Place();
        if (_host.Atlas.Version != _atlasVersion)
        {
            _activeDirty = true;
            _atlasVersion = _host.Atlas.Version;
        }
        var origin = _origin.Value;
        if (_savedDirty)
        {
            _saved.Write(origin, _colors[0]);
            _savedDirty = false;
        }
        if (_activeDirty)
        {
            _active.Write(origin, Bearing);
            _activeDirty = false;
        }
        if (!_labelDirty) return;
        OfferLabel();
        _labelDirty = false;
    }

    /// <summary>The placer keeps a label until its next pass; one that is
    /// not at the next waypoint as it is drawn now is not shown
    /// meanwhile.</summary>
    void IPlacedLabelStyle.Style(in PlacedLabel label, ref WorldPoint anchor, ref Rgba tint)
    {
        if (!_active.IsDrawn || label.Key != _labelKey || label.Anchor != _active.NextDrawn) tint = Rgba.Transparent;
    }

    private void OfferLabel()
    {
        if (!_active.IsDrawn)
        {
            if (_candidateCount == 0) return;
            _candidateCount = 0;
            _candidate[0] = default;
            LabelChanged();
            return;
        }
        bool compact = _viewportWidth <= CompactMaxWidthPx || _viewportHeight <= CompactMaxHeightPx;
        int chars = (int)(Math.Min(PointTextMaxPx, PointTextViewportShare * _viewportWidth) / PointCharPx);
        string text = RouteTexts.Next(_active.Next, LabelOf(_active.Next), chars, compact);
        // The placer and the atlas know a text by its instance.
        if (_candidateCount == 1 && text == _candidate[0].Text) text = _candidate[0].Text;
        var candidate = new LabelCandidate(_labelKey, _active.NextDrawn, LabelOffsetPx, 0, LabelAlign.Right,
            LabelPriority.OwnShip, LabelLook.RouteWaypoint, text, 0) { AnchorIsPlaced = true };
        if (_candidateCount == 1 && candidate == _candidate[0]) return;
        _candidate[0] = candidate;
        _candidateCount = 1;
        LabelChanged();
    }

    private void LabelChanged()
    {
        _labelVersion++;
        // Style hides the one placed before in this frame.
        _label.Invalidate();
    }

    private Rgba Bearing => _colors[1];

    private void OnColors()
    {
        _active.SetColors(Bearing, _colors[2]);
        _savedDirty = _activeDirty = true;
    }

    /// <summary>Takes the layer off the engine: its stages, hit and label
    /// source, gestures and batches. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _calls.Close();
        _host.Gesture -= _onGesture;
        _host.RemoveStage(FramePhase.Layers, this);
        _host.RemoveStage(FramePhase.Labels, _labelStage);
        _host.RemoveHitSource(this);
        _host.RemoveLabelSource(this);
        _label.Dispose();
        _active.Dispose();
        _saved.Dispose();
        _colors.Dispose();
        // The removals reach the renderer in the next frame.
        _host.RequestFrame();
    }

    private sealed class LabelStage(RouteLayer layer) : IFrameStage
    {
        public void Run(double t) => layer._label.Write(layer._origin.Value);
    }
}

/// <summary>What a route's popup says of it.</summary>
internal readonly record struct RouteInfo(string? Name, int WaypointCount, double TotalNm);
