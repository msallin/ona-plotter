using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using OnaPlotter.Services.Map;
using static OnaPlotter.Tests.Engine.ViewRig;

namespace OnaPlotter.Tests.Engine;

/// <summary>The long-press and right-click menu (<see cref="ContextMenuLayer"/>) over open
/// chart and drawn features alike, on a <see cref="ViewRig"/>.</summary>
public class ContextMenuLayerTests
{
    [Test]
    public async Task A_Long_Press_On_Open_Chart_Opens_The_Menu_With_Its_Arguments()
    {
        var r = new ViewRig(bearing: 30);
        var at = new ScreenPoint(300, 200);
        var (lat, lon) = Projection.ToLatLon(r.Cam.ScreenToWorld(at));

        LongPress(r, at.X, at.Y);
        await r.Calls();

        var menu = r.Page.Menus.Single();
        await Assert.That(menu.Lat).IsEqualTo(lat).Within(1e-12);
        await Assert.That(menu.Lon).IsEqualTo(lon).Within(1e-12);
        await Assert.That((menu.X, menu.Y, menu.MapHeight)).IsEqualTo((300.0, 200.0, H));
        // Mercator: metres per CSS px at the point, any bearing.
        await Assert.That(menu.MetersPerPixel).IsEqualTo(Projection.MetersPerWorldUnit(lat) / r.Cam.Scale).Within(1e-12);
        await Assert.That(menu.MetersPerPixel).IsGreaterThan(20.0);
        await Assert.That(menu.MetersPerPixel).IsLessThan(25.0);
        // The release after it is no tap: the menu is not dismissed.
        await Assert.That(r.Page.Calls).DoesNotContain("dismiss");
    }

    [Test]
    public async Task The_Menu_Keeps_Clear_Of_The_Right_Edge_And_Inside_The_Map()
    {
        var r = new ViewRig();
        LongPress(r, 1020, 760);
        LongPress(r, 1, 100);
        await r.Calls();

        await Assert.That((r.Page.Menus[0].X, r.Page.Menus[0].Y)).IsEqualTo((W - ContextMenuLayer.MenuWidthPx, 760.0));
        await Assert.That(r.Page.Menus[1].X).IsEqualTo(ContextMenuLayer.MinLeftPx);
    }

    [Test]
    public async Task A_Long_Press_Or_Right_Click_On_A_Drawn_Feature_Opens_The_Menu()
    {
        // The helm long-presses beside a route to put a waypoint there.
        var r = new ViewRig();
        r.Host.AddHitSource(new Feature(r.Cam.ScreenToWorld(new ScreenPoint(310, 210))));

        LongPress(r, 300, 200);     // within the finger's 44 px of it
        r.Pointer(PointerEventType.Down, 2, 310, 210, PointerKind.Mouse, buttons: 2);
        r.Bridge.Settle(200);
        await r.Calls();

        await Assert.That(r.Page.Menus.Select(m => (m.X, m.Y))).IsEquivalentTo([(300.0, 200.0), (310.0, 210.0)]);
    }

    [Test]
    public async Task A_Press_A_Layer_Captured_Never_Opens_The_Menu()
    {
        var r = new ViewRig();
        r.Host.Gesture += e =>
        {
            if (e.Kind == GestureKind.Press) r.Host.Gestures.TryCapture(e.PointerId);
        };

        LongPress(r, 300, 200);
        await r.Calls();

        await Assert.That(r.Page.Menus).IsEmpty();
    }

    [Test]
    public async Task A_Long_Press_Under_A_Banner_That_Popped_In_Opens_Nothing_One_That_Opens_Buzzes()
    {
        var r = new ViewRig();
        // An alarm banner over the top 100 px of the chart by the time it fires.
        r.Overlay.CoversAt = p => p.Y < 100;

        LongPress(r, 300, 50);
        LongPress(r, 300, 400);
        await r.Calls();

        await Assert.That(r.Page.Menus.Single().Y).IsEqualTo(400.0);
        await Assert.That(r.Overlay.Buzzes).IsEquivalentTo([ContextMenuLayer.LongPressVibrateMs]);
    }

    [Test]
    public async Task A_Chart_With_No_Page_Over_It_Opens_The_Menu_Too()
    {
        var r = new ViewRig();
        var page = new FakeMapPageCallbacks();
        var calls = new PageCalls<IMapPageCallbacks>(page, r.Log, "[map]");
        using var menu = new ContextMenuLayer(r.Host, calls, r.Edits, overlay: null);

        LongPress(r, 300, 200);
        await calls.Run;

        await Assert.That(page.Menus.Single().X).IsEqualTo(300.0);
    }

    [Test]
    public async Task No_Menu_While_An_Edit_Owns_The_Presses()
    {
        var r = new ViewRig();
        r.Edits.IsActive = true;

        LongPress(r, 300, 200);
        r.Pointer(PointerEventType.Down, 1, 300, 200, PointerKind.Mouse, buttons: 2);
        r.Bridge.Settle(200);
        await r.Calls();

        await Assert.That(r.Page.Calls.Where(c => c != "bounds")).IsEmpty();
    }

    [Test]
    public async Task A_Right_Click_Opens_The_Menu_And_A_Mouse_Never_Long_Presses()
    {
        var r = new ViewRig();

        r.Pointer(PointerEventType.Down, 1, 400, 300, PointerKind.Mouse);
        r.Frames(1000);
        r.Pointer(PointerEventType.Up, 1, 400, 300, PointerKind.Mouse);
        r.Bridge.Settle(200);
        await r.Calls();
        await Assert.That(r.Page.Menus).IsEmpty();

        r.Pointer(PointerEventType.Down, 2, 450, 320, PointerKind.Mouse, buttons: 2);
        r.Pointer(PointerEventType.Up, 2, 450, 320, PointerKind.Mouse);
        r.Bridge.Settle(200);
        await r.Calls();
        await Assert.That(r.Page.Menus.Single().X).IsEqualTo(450.0);
    }

    [Test]
    public async Task A_Tap_Dismisses_The_Menu_On_A_Feature_And_On_Open_Chart()
    {
        var r = new ViewRig();
        r.Host.AddHitSource(new Feature(r.Cam.ScreenToWorld(new ScreenPoint(100, 100))));

        foreach (var (x, y) in new[] { (100.0, 100.0), (600.0, 400.0) })
        {
            r.Pointer(PointerEventType.Down, 1, x, y);
            r.Bridge.Frame(400);
            r.Pointer(PointerEventType.Up, 1, x, y);
            r.Bridge.Settle(200);
        }
        await r.Calls();

        await Assert.That(r.Page.Calls.Where(c => c != "bounds")).IsEquivalentTo(["dismiss", "dismiss"]);
    }
}
