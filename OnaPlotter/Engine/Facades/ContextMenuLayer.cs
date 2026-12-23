using OnaPlotter.Services.Map;

namespace OnaPlotter.Engine.Facades;

/// <summary>What the page puts over the chart (<c>js/gl/glPageOverlay.js</c>
/// in the browser, a fake in the tests).</summary>
public interface IPageOverlay
{
    /// <summary>Whether an alarm banner or the auth warning chip is on top at
    /// chart point <paramref name="point"/> now.</summary>
    bool Covers(ScreenPoint point);

    /// <summary>A short buzz, where the device has one.</summary>
    void Vibrate(int ms);
}

/// <summary>
/// The chart's "create here" menu on Engine A. A touch long-press (700 ms
/// still within 8 px) or a right-click opens it wherever it lands, over
/// route lines and AIS targets too, as on the Leaflet chart: the helm
/// long-presses beside a route to put a waypoint there. Only a press that
/// something claimed opens nothing: a pointer a layer captured
/// (<see cref="GestureRecognizer.TryCapture"/>, which never long-presses)
/// and any press during an edit. As on the Leaflet chart, a long-press whose point an
/// alarm banner or the auth chip covers by the time it fires
/// (<see cref="IPageOverlay"/>: a banner that popped in under the held
/// finger) opens nothing, and one that opens the menu buzzes
/// (<see cref="LongPressVibrateMs"/>). A tap on open chart (a miss of
/// <see cref="GlEngineHost.HitTest"/>; a tap on a feature is that
/// feature's) closes an open menu. While an edit owns the presses (<see cref="IEditSessionState"/>,
/// the page's: a route or polygon edit, or a measurement, whose layer
/// answers its own long-press) neither happens.
/// <para>The page gets the Leaflet chart's arguments: the point, where the
/// menu goes (the press, kept 5 px from the left and
/// <see cref="MenuWidthPx"/> from the right edge, inside the height), the
/// map's height (<c>ContextMenuPlacement</c> picks the direction from it),
/// and the ground metres per CSS px at the point.</para>
/// </summary>
public sealed class ContextMenuLayer : IDisposable
{
    /// <summary>The menu's width the placement keeps clear of the right edge.</summary>
    public const double MenuWidthPx = 175;

    /// <summary>The least distance of the menu from the left edge.</summary>
    public const double MinLeftPx = 5;

    /// <summary>The buzz of a long-press that opens the menu
    /// (<c>navigator.vibrate(30)</c>).</summary>
    public const int LongPressVibrateMs = 30;

    private readonly GlEngineHost _host;
    private readonly PageCalls _page;
    private readonly IEditSessionState _edits;
    private readonly IPageOverlay? _overlay;

    public ContextMenuLayer(GlEngineHost host, PageCalls page, IEditSessionState? edits = null, IPageOverlay? overlay = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _page = page ?? throw new ArgumentNullException(nameof(page));
        _edits = edits ?? NoEdit.Instance;
        _overlay = overlay;
        _host.Gesture += OnGesture;
    }

    private void OnGesture(GestureEvent e)
    {
        switch (e.Kind)
        {
            case GestureKind.LongPress:
                if (_edits.IsActive || _overlay?.Covers(e.Position) == true) return;
                _overlay?.Vibrate(LongPressVibrateMs);
                Open(e.Position);
                return;
            case GestureKind.ContextClick:
                if (_edits.IsActive) return;
                Open(e.Position);
                return;
            case GestureKind.Tap:
                if (_edits.IsActive || _host.HitTest(e.Position, e.Pointer).IsHit) return;
                _page.Post(static (p, _) =>
                {
                    p.OnDismissContextMenu();
                    return Task.CompletedTask;
                }, 0, "context menu dismiss");
                return;
        }
    }

    private void Open(ScreenPoint at)
    {
        var camera = _host.Camera;
        var (lat, lon) = Projection.ToLatLon(camera.ScreenToWorld(at));
        double w = camera.ViewportWidth, h = camera.ViewportHeight;
        double x = Math.Max(Math.Min(at.X, w - MenuWidthPx), MinLeftPx);
        double y = Math.Clamp(at.Y, 0, h);
        // Mercator is conformal: one CSS px is 1 / scale world units in any
        // direction, also on a turned chart.
        double mpp = Projection.MetersPerWorldUnit(lat) / camera.Scale;
        var menu = new Menu(lat, Projection.NormalizeLongitude(lon), x, y, h, double.IsFinite(mpp) ? mpp : 0);
        _page.Post(static (p, m) => p.OnMapContextMenu(m.Lat, m.Lon, m.X, m.Y, m.MapHeight, m.MetersPerPixel), menu,
            "context menu");
    }

    public void Dispose() => _host.Gesture -= OnGesture;

    private readonly record struct Menu(double Lat, double Lon, double X, double Y, double MapHeight, double MetersPerPixel);

    private sealed class NoEdit : IEditSessionState
    {
        public static readonly NoEdit Instance = new();
        public bool IsActive => false;
    }
}
