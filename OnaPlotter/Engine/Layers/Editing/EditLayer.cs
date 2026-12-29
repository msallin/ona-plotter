using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Editing;

/// <summary>
/// Route editing, polygon editing and measuring on the chart: the three
/// edit sessions, how they are drawn (<see cref="EditTool"/>) and the
/// gestures that edit them.
///
/// <para><b>Taps</b> go to one tool: the ruler while it is on, else the
/// route, else the polygon. A tap on a handle does nothing, a tap on the
/// route's or the ruler's line inserts a point there, any other adds one,
/// whatever feature is under it. On a waypoint of the active route the point
/// is exactly the waypoint's position; on the own boat the ruler's point
/// follows the boat. The second tap of a double tap adds nothing, and double-tap
/// zoom is off while a tool is on. A long press or a context click clears
/// the ruler, which stays on.</para>
///
/// <para><b>Drags.</b> A press on a handle takes the pointer
/// (<see cref="GestureRecognizer.TryCapture"/>); from the slop on the vertex
/// follows it at the screen offset it was taken at, so a turned chart needs
/// nothing special. A cancelled drag puts the vertex back. An edit from the
/// page ends the drag, and what is left of the gesture moves nothing.</para>
///
/// <para><b>Nothing else moves the geometry</b>: no server update reaches a
/// session, and a lost WebGL context only cancels a drag. The one thing that
/// follows the boat is the ruler's vessel point.</para>
///
/// <para><b><see cref="DrawingChanged"/></b> comes with the frame that draws a
/// change of the route or the polygon, so once however many moves of a drag
/// the frame took in.</para>
/// </summary>
public sealed class EditLayer : IEditLayer, IOwnFrameListener, IOwnPositionListener, IHitSource, IFrameStage, IDisposable
{
    internal const string NoFixNotice = "No position fix: cannot measure from the boat";

    private readonly GlEngineHost _host;
    private readonly Action<string> _notify;
    private readonly Action<bool> _crosshair;
    private readonly Func<HitResult, bool> _isOwnBoat;
    private readonly Func<HitResult, (double Lat, double Lon)?> _snapTo;
    private readonly RouteEditSession _route = new();
    private readonly PolygonEditSession _polygon = new();
    private readonly MeasureSession _measure = new();
    private readonly MeasureTool _ruler;
    private readonly RouteEditTool _routeTool;
    private readonly PolygonEditTool _polygonTool;
    // By who gets a tap.
    private readonly EditTool[] _tools;
    private readonly HitTester _lineTester = new();
    private readonly LabelStage _labelStage;
    private readonly Action<GestureEvent> _onGesture;

    // The handle the pointer holds, none when null, and where the vertex was
    // from the pointer when it was taken.
    private EditTool? _held;
    private int _heldIndex;
    private ScreenPoint _heldOffset;
    private bool _crosshairShown;
    // The versions DrawingChanged told of last.
    private long _toldRoute, _toldPolygon;
    private bool _disposed;

    /// <param name="host">The engine.</param>
    /// <param name="glyphs">The label atlas.</param>
    /// <param name="notify">Tells the helm why nothing happened.</param>
    /// <param name="crosshair">Shows the crosshair cursor, or the chart's
    /// own again.</param>
    /// <param name="isOwnBoat">Whether a hit is the own boat.</param>
    /// <param name="snapTo">The position a hit has a point put on, null for
    /// where the tap was.</param>
    public EditLayer(GlEngineHost host, GlyphAtlas glyphs, Action<string> notify, Action<bool> crosshair,
        Func<HitResult, bool> isOwnBoat, Func<HitResult, (double Lat, double Lon)?> snapTo)
    {
        _host = host;
        _notify = notify ?? throw new ArgumentNullException(nameof(notify));
        _crosshair = crosshair;
        _isOwnBoat = isOwnBoat ?? throw new ArgumentNullException(nameof(isOwnBoat));
        _snapTo = snapTo ?? throw new ArgumentNullException(nameof(snapTo));
        _ruler = new MeasureTool(host, glyphs, _measure, 0);
        _routeTool = new RouteEditTool(host, glyphs, _route, 1);
        _polygonTool = new PolygonEditTool(host, glyphs, _polygon, 0);
        _tools = [_ruler, _routeTool, _polygonTool];
        _labelStage = new LabelStage(this);
        host.AddStage(FramePhase.Layers, this);
        host.AddStage(FramePhase.Labels, _labelStage);
        host.AddHitSource(this);
        _onGesture = OnGesture;
        host.Gesture += _onGesture;
    }

    internal RouteEditSession Route => _route;
    internal PolygonEditSession Polygon => _polygon;
    internal MeasureSession Measure => _measure;
    internal EditTool RulerTool => _ruler;
    internal EditTool RouteTool => _routeTool;
    internal EditTool PolygonTool => _polygonTool;

    // The tool taps go to, null when none is on.
    private EditTool? Current
    {
        get
        {
            foreach (var tool in _tools)
                if (tool.Session.IsActive) return tool;
            return null;
        }
    }

    // --- The page ---------------------------------------------------------------------------

    public event Action? DrawingChanged;

    public void StartRouteEdit() => Edit(static l => l._route.Start());

    public void StopRouteEdit() => Edit(static l => l._route.Stop());

    public void LoadRouteForEdit(double[][] coords) =>
        Load(coords, static (l, c) => l._route.Load(c), static l => l._route.Stop());

    public void RemoveRouteEditWaypoint(int index) => Edit(l => l._route.Remove(index));

    public void ReverseEditRoute() => Edit(static l => l._route.Reverse());

    public void UndoRouteEdit() => Edit(static l => l._route.Undo());

    public RouteEditState? GetEditRouteState() =>
        Read(static l => l._route.IsActive ? l._route.ToEditState() : null);

    public void StartPolygonEdit() => Edit(static l => l._polygon.Start());

    public void LoadPolygonForEdit(double[][] coords) =>
        Load(coords, static (l, c) => l._polygon.Load(c), static l => l._polygon.Stop());

    public void StopPolygonEdit() => Edit(static l => l._polygon.Stop());

    public void UndoLastPolygonVertex() => Edit(static l => l._polygon.UndoLastVertex());

    public void RemovePolygonEditVertex(int index) => Edit(l => l._polygon.Remove(index));

    public double[][]? GetPolygonEditCoords() =>
        Read(static l => l._polygon.IsActive ? l._polygon.ToCoords() : null);

    public void SetMeasureMode(bool active) => Edit(l => l._measure.SetActive(active));

    public void MeasureFromVesselTo(double lat, double lon) => Edit(l =>
    {
        if (!l._measure.FromVesselTo(lat, lon)) l._notify(NoFixNotice);
    });

    public void MeasureFromPoint(double lat, double lon) => Edit(l => l._measure.FromPoint(lat, lon));

    /// <summary>The own boat's fix, null for a stale one: the ruler's legs
    /// at the boat are then no longer measured.</summary>
    public void SetBoatPosition(double? lat, double? lon)
    {
        if (_disposed) return;
        bool drawn = lat is { } y && lon is { } x ? _measure.SetBoatPosition(y, x) : _measure.LoseBoatPosition();
        if (drawn) _host.RequestFrame();
    }

    /// <summary>The ruler shows its bearings in the frame's reference.</summary>
    public void ApplyFrame(FramePayload frame)
    {
        if (_disposed) return;
        if (_ruler.SetReference(frame.BearingRef) && _measure.IsActive) _host.RequestFrame();
    }

    /// <summary>The units of the legs, the ruler and a drag.</summary>
    public void SetUnits(UnitSystem units)
    {
        if (_disposed) return;
        foreach (var tool in _tools) tool.SetUnits(units);
        _host.RequestFrame();
    }

    private T? Read<T>(Func<EditLayer, T?> read) where T : class
    {
        if (_disposed) return null;
        _host.TakeInput();
        return read(this);
    }

    // One edit: the page's, or a gesture's that clears. It ends a drag, also
    // one of another session or when it changes nothing, with the vertex
    // where it is.
    private void Edit(Action<EditLayer> edit)
    {
        if (_disposed) return;
        _host.TakeInput();
        var held = _held;
        _held = null;
        try
        {
            edit(this);
        }
        finally
        {
            held?.Session.EndDrag();
            Refresh();
        }
    }

    // Rows that are no positions stop the session: with an empty one on, the
    // helm's save would replace the route with nothing. The page tells the
    // helm.
    private void Load(double[][] coords, Action<EditLayer, double[][]> load, Action<EditLayer> stop) => Edit(l =>
    {
        try { load(l, coords); }
        catch (ArgumentException)
        {
            stop(l);
            throw;
        }
    });

    private void Refresh()
    {
        _host.Gestures.DoubleTapZoomEnabled = Current is null;
        if (_measure.IsActive != _crosshairShown)
        {
            _crosshairShown = _measure.IsActive;
            _crosshair(_crosshairShown);
        }
        _host.RequestFrame();
    }

    // --- Gestures ---------------------------------------------------------------------------

    private void OnGesture(GestureEvent e)
    {
        switch (e.Kind)
        {
            case GestureKind.Press:
                _held = null;
                if (Current is { } tool) TryTake(tool, e);
                break;
            case GestureKind.DragStart:
                if (_held?.Session.BeginDrag(_heldIndex) == true) Drag(e.Position);
                else _held = null;
                break;
            case GestureKind.DragMove:
                if (_held is not null) Drag(e.Position);
                break;
            case GestureKind.DragEnd:
                if (_held is { } held && (e.Cancelled ? held.Session.CancelDrag() : held.Session.EndDrag())) _host.RequestFrame();
                _held = null;
                break;
            case GestureKind.Tap:
                _held = null;
                if (!e.SecondTap && Current is { } tapped) Tap(tapped, e);
                break;
            case GestureKind.LongPress:
            case GestureKind.ContextClick:
                if (_measure.IsActive) Edit(static l => l._measure.Clear());
                break;
        }
    }

    private void TryTake(EditTool tool, in GestureEvent e)
    {
        var hit = _host.HitTest(e.Position, e.Pointer);
        if (!tool.IsHandle(hit) || !tool.IsDraggable((int)hit.Target.Key) || !_host.Gestures.TryCapture(e.PointerId)) return;
        _held = tool;
        _heldIndex = (int)hit.Target.Key;
        _heldOffset = _host.Camera.WorldToScreen(tool.Drawn(_heldIndex)) - e.Position;
    }

    private void Drag(ScreenPoint pointer)
    {
        var (lat, lon) = PositionAt(pointer + _heldOffset);
        if (_held!.Session.DragTo(lat, lon)) _host.RequestFrame();
    }

    private void Tap(EditTool tool, in GestureEvent e)
    {
        var hit = _host.HitTest(e.Position, e.Pointer);
        if (tool.IsHandle(hit)) return;
        var (lat, lon) = _snapTo(hit) ?? PositionAt(e.Position);
        if (tool == _ruler && _isOwnBoat(hit))
        {
            // Once on the boat is enough: another point there has no length.
            if (_measure.Count > 0 && _measure.Points[^1].IsVessel) return;
            if (!_measure.AddVessel()) _notify(NoFixNotice);
        }
        else
        {
            _lineTester.Begin(_host.Camera, e.Position, e.Pointer);
            tool.Session.Tap(lat, lon, tool.IsOnLine(_lineTester));
        }
        Refresh();
    }

    // The position under a screen point, on the map at its edges.
    private (double Lat, double Lon) PositionAt(ScreenPoint at)
    {
        var p = _host.Camera.ScreenToWorld(at);
        var (lat, lon) = Projection.ToLatLon(new WorldPoint(Projection.WrapX(p.X), Math.Clamp(p.Y, 0, 1)));
        return (lat, Projection.NormalizeLongitude(lon));
    }

    void IHitSource.Test(HitTester tester)
    {
        foreach (var tool in _tools) tool.Test(tester);
    }

    // --- Frame ------------------------------------------------------------------------------

    void IFrameStage.Run(double t)
    {
        foreach (var tool in _tools)
        {
            tool.Place();
            tool.OfferLabels();
        }
        if (_route.Version == _toldRoute && _polygon.Version == _toldPolygon) return;
        _toldRoute = _route.Version;
        _toldPolygon = _polygon.Version;
        DrawingChanged?.Invoke();
    }

    // After the glyph atlas took this frame's texts.
    private sealed class LabelStage(EditLayer layer) : IFrameStage
    {
        public void Run(double t)
        {
            foreach (var tool in layer._tools) tool.Draw();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _held = null;
        _host.Gesture -= _onGesture;
        _host.RemoveHitSource(this);
        _host.RemoveStage(FramePhase.Layers, this);
        _host.RemoveStage(FramePhase.Labels, _labelStage);
        _host.Gestures.DoubleTapZoomEnabled = true;
        if (_crosshairShown) _crosshair(false);
        foreach (var tool in _tools) tool.Dispose();
        _host.RequestFrame();
    }
}
