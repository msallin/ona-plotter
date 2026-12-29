using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Map;
using static OnaPlotter.Tests.Engine.ViewRig;

namespace OnaPlotter.Tests.Engine;

/// <summary>Which tiles the <see cref="ViewLayer"/>'s camera asks for: only the visible
/// ones while the helm moves the view, the rings once it rests.</summary>
public class ViewRingTilesTests
{
    // A settled view over one chart, its rings in; `Requested` loads what
    // is asked for in each frame and says whether any of it was a ring tile.
    private static (ViewRig R, Func<bool> Requested) WithChart()
    {
        var r = new ViewRig(settle: false);
        r.Host.Tiles.Add("osm/{z}/{x}/{y}.png", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1.0);
        r.Bridge.Settle();
        return (r, () =>
        {
            var selection = r.Host.Frame.Charts.Single().Selection;
            bool ring = r.Bridge.Pending.Values.Any(t => !selection.IsVisible(new TileId(t.Z, t.X, t.Y)));
            r.Bridge.LoadAll();
            return ring;
        });
    }

    [Test]
    [Arguments("wheel")]
    [Arguments("button")]
    [Arguments("fly")]
    [Arguments("drag")]
    public async Task While_The_Helm_Moves_The_View_Only_Visible_Tiles_Are_Requested_Then_The_Rings_By_Themselves(string how)
    {
        var (r, ringRequested) = WithChart();
        bool early = false;
        void Frame()
        {
            if (r.Bridge.FrameRequested) r.Bridge.Frame();
            else r.Bridge.Clock += 16;
            early |= ringRequested();
        }
        switch (how)
        {
            case "wheel":
                for (int step = 0; step < 6; step++)
                {
                    r.Wheel(W / 2, H / 2, -100);
                    for (int i = 0; i < 8; i++) Frame();
                }
                break;
            case "button": r.View.ZoomByLevels(zoomIn: true, 3); break;
            case "fly": r.View.FlyToSearchResult(Lat + 0.5, Lon, 14); break;
            case "drag":
                r.Pointer(PointerEventType.Down, 1, 100, 400);
                Frame();
                for (int i = 1; i <= 20; i++)
                {
                    r.Pointer(PointerEventType.Move, 1, 100 + 40 * i, 400);
                    Frame();
                }
                for (int i = 0; i < 20; i++) Frame(); // the finger rests before it lifts
                r.Pointer(PointerEventType.Up, 1, 900, 400);
                break;
        }
        for (int guard = 0; r.Bridge.FrameRequested; guard++)
        {
            if (guard == 1000) throw new InvalidOperationException("the view never came to rest");
            Frame();
        }
        await Assert.That(early).IsFalse();
        // At rest, no frame drawn: the wake timer (armed anew when it runs
        // before the last move's settle time is over) sends the rings.
        double rested = r.Bridge.Clock;
        for (int wakes = 0; wakes < 2 && !r.Bridge.FrameRequested; wakes++) r.Bridge.FireWake();
        await Assert.That(r.Bridge.Clock - rested).IsLessThanOrEqualTo(MapFrame.RingSettleMs);
        r.Bridge.Frame(0);
        await Assert.That(ringRequested()).IsTrue();
        r.Bridge.Settle();
        await Assert.That(r.Bridge.FrameRequested).IsFalse();
        await Assert.That(r.Bridge.WakeDelayMs).IsNull();
    }

    [Test]
    public async Task Following_The_Boat_Course_Up_Keeps_Requesting_Ring_Tiles()
    {
        var (r, ringRequested) = WithChart();
        r.View.SetMapOrientation(OrientationMode.Course);
        r.View.SetFollow(true);
        r.Fix(courseDeg: 0);
        r.Bridge.Settle(200);
        // A fast boat in a long turn, a fix every 100 ms: the view never rests.
        bool prefetched = false;
        for (int fix = 1; fix <= 100; fix++)
        {
            r.Fix(Lat + 0.002 * fix, Lon, courseDeg: 2 * fix);
            for (int i = 0; i < 6; i++)
            {
                if (r.Bridge.FrameRequested) r.Bridge.Frame();
                else r.Bridge.Clock += 16;
                prefetched |= ringRequested();
            }
        }
        await Assert.That(prefetched).IsTrue();
    }
}
