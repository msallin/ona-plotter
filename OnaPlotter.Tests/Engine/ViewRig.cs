using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// A <see cref="ViewLayer"/> on a <see cref="GlEngineHost"/> through
/// <see cref="FakeGlBridge"/>, the page's callbacks recorded by
/// <see cref="FakeMapPageCallbacks"/>: what <see cref="ViewLayerTests"/> and
/// the tests of its camera, menu and keyboard drive.
/// </summary>
internal sealed class ViewRig
{
    public const double Lat = 54.3233, Lon = 10.1394;
    public const double W = 1024, H = 768;

    public ViewRig(double bearing = 0, bool keyboard = true, bool settle = true)
    {
        Host = new GlEngineHost(Bridge, new MapEngineHealth(), TileBudget.For(false), Log, 0, 20);
        Host.Mount("map");
        Host.Camera.ZoomStep = 0.5;
        Host.Camera.JumpTo(Projection.ToWorld(Lat, Lon), 12, bearing);
        if (keyboard) Keys = new FakeKeyboardInput();
        View = new ViewLayer(Host, Page, Log, Edits, Time, Keys, Overlay, Visibility);
        if (settle) Bridge.Settle();
    }

    public FakeTimeProvider Time { get; } = new();
    public FakePageVisibility Visibility { get; } = new() { Initially = false };
    public Overlay Overlay { get; } = new();
    public FakeGlBridge Bridge { get; } = new();
    public RecordingLogger<ViewRig> Log { get; } = new();
    public FakeMapPageCallbacks Page { get; } = new();
    public FakeKeyboardInput? Keys { get; }
    public FakeEditSession Edits { get; } = new();
    public GlEngineHost Host { get; }
    public ViewLayer View { get; }
    public MapCamera Cam => Host.Camera;

    public async Task Calls() => await View.CallbacksRun;

    /// <summary>The bounds debounce runs out; its report reaches the page.</summary>
    public async Task Debounced()
    {
        Time.Advance(ViewLayer.BoundsDebounce);
        await Calls();
    }

    public void Pointer(PointerEventType type, int id, double x, double y, PointerKind kind = PointerKind.Touch,
        int buttons = 1) => Bridge.Pointer(type, id, x, y, kind, type is PointerEventType.Up ? 0 : buttons);

    public void Wheel(double x, double y, double dy) =>
        Host.OnPointer((double)PointerEventType.Wheel, 0, x, y, dy, Bridge.Clock, 0, (double)PointerKind.Mouse);

    /// <summary>Runs <paramref name="ms"/> of requested frames.</summary>
    public void Frames(double ms)
    {
        for (double end = Bridge.Clock + ms; Bridge.Clock < end && Bridge.FrameRequested;) Bridge.Frame();
    }

    /// <summary>A fix at the given place, with these up-angles and this
    /// speed.</summary>
    public void Fix(double lat = Lat, double lon = Lon, double? headDeg = null, double? courseDeg = null,
        double? speedMps = null, double? waypointDeg = null) =>
        View.ApplyFrame(new ViewFrame(true, lat, lon, new UpAngles(Rad(headDeg), Rad(courseDeg), Rad(waypointDeg)), speedMps,
            Rad(courseDeg)));

    public void Drag(double x0, double y0, double x1, double y1, int id = 1)
    {
        Pointer(PointerEventType.Down, id, x0, y0);
        Bridge.Frame();
        for (int i = 1; i <= 5; i++)
        {
            Pointer(PointerEventType.Move, id, x0 + (x1 - x0) * i / 5, y0 + (y1 - y0) * i / 5);
            Bridge.Frame();
        }
        Frames(200); // the finger rests before it lifts: no coast
        Pointer(PointerEventType.Up, id, x1, y1);
        Bridge.Settle();
    }

    // A feature covering a screen point, in a slot.
    public sealed class Feature(WorldPoint at) : IHitSource
    {
        public void Test(HitTester tester) =>
            tester.TestIcon(new HitTarget(SceneSlot.Icons, 0, default, 1), at, IconRect.Centered(20, 20));
    }

    public static double Px(ScreenPoint a, ScreenPoint b) => (a - b).Length;

    public static WorldPoint Boat => Projection.ToWorld(Lat, Lon);

    public static void LongPress(ViewRig r, double x, double y)
    {
        r.Pointer(PointerEventType.Down, 1, x, y);
        r.Frames(GestureRecognizer.LongPressMs + 50);
        r.Pointer(PointerEventType.Up, 1, x, y);
        r.Bridge.Settle(200);
    }

    private static double? Rad(double? deg) => deg * Math.PI / 180;
}

internal sealed class Overlay : IPageOverlay
{
    public Func<ScreenPoint, bool> CoversAt { get; set; } = _ => false;
    public List<int> Buzzes { get; } = [];
    public bool Covers(ScreenPoint point) => CoversAt(point);
    public void Vibrate(int ms) => Buzzes.Add(ms);
}
