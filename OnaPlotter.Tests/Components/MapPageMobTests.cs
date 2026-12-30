using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests.Components;

/// <summary>The MOB button of the Map page against a store that other devices
/// write to: it follows the store, and one tap never clears a MOB.</summary>
public class MapPageMobTests
{
    private const string Theirs = "notifications.mob.theirs";
    private const string Button = ".map-controls button.ctrl-btn-mob";

    private static Task RaisedElsewhereAsync(MapPageFixture page) =>
        page.Cut.InvokeAsync(() => page.Notifications.Apply(Theirs, "emergency", "MOB"));

    private static bool Lit(MapPageFixture page) => page.Cut.Find(Button).ClassList.Contains("active");

    private static Task<List<string>> MobsAsync(MapPageFixture page) => page.Cut.InvokeAsync(() =>
        page.Notifications.Active.Select(n => n.Path).ToList());

    [Test]
    public async Task A_Mob_Of_Another_Device_Lights_And_Unlights_The_Button()
    {
        await using var page = await new MapPageFixture().RenderAsync();

        await RaisedElsewhereAsync(page);
        await page.Until(() => Lit(page));

        await page.Cut.InvokeAsync(() => page.Notifications.Clear(Theirs));
        await page.Until(() => !Lit(page));
    }

    [Test]
    public async Task A_Mob_Raised_While_The_Chart_Still_Starts_Lights_The_Button()
    {
        var engine = new TaskCompletionSource();
        await using var page = new MapPageFixture { EngineGate = engine.Task };
        await page.OpenAsync();

        await RaisedElsewhereAsync(page);

        await page.Until(() => Lit(page));
        engine.SetResult();
        await page.ReadyAsync();
    }

    [Test]
    public async Task One_Tap_Does_Not_Clear_A_Mob_Another_Device_Raised()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await RaisedElsewhereAsync(page);

        await page.ClickElementAsync(Button);

        await Assert.That(await MobsAsync(page)).IsEquivalentTo([Theirs]);
        await Assert.That(page.Cut.Find(Button).TextContent).Contains("Confirm?");
    }

    [Test]
    public async Task A_Raise_Never_Clears_A_Mob_That_Is_Up()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await RaisedElsewhereAsync(page);
        var raise = page.Cut.FindComponent<MapControls>().Instance.OnRaiseMob;

        await page.Cut.InvokeAsync(() => raise.InvokeAsync());

        var mobs = await MobsAsync(page);
        await Assert.That(mobs).Count().IsEqualTo(2);
        await Assert.That(mobs).Contains(Theirs);
    }

    [Test]
    public async Task A_Clear_Of_A_Mob_That_Was_Cleared_Elsewhere_Raises_Nothing()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        var clear = page.Cut.FindComponent<MapControls>().Instance.OnClearMob;

        await page.Cut.InvokeAsync(() => clear.InvokeAsync());

        await Assert.That(await MobsAsync(page)).IsEmpty();
        await Assert.That(page.Told).IsEmpty();
    }

    [Test]
    public async Task The_M_Key_Raises_At_Once_And_Clears_On_The_Second_Press()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        Task PressM() => page.Cut.InvokeAsync(() => page.Cut.Instance.OnKeyShortcut("m"));

        await PressM();
        await Assert.That(await MobsAsync(page)).Count().IsEqualTo(1);
        await PressM();
        await Assert.That(await MobsAsync(page)).Count().IsEqualTo(1);
        await Assert.That(page.Told).Contains("Press M again to clear the MOB");
        await PressM();

        await Assert.That(await MobsAsync(page)).IsEmpty();
    }

    [Test]
    public async Task A_Mob_Waypoint_Without_A_Name_Is_Called_By_Its_Short_Id()
    {
        const string id = "abcdef123456";
        await using var page = new MapPageFixture();
        page.Waypoints.Waypoints.Add(new() { Id = id, Name = " ", Latitude = 47, Longitude = 8, IsMob = true });
        var files = page.JSInterop.SetupModule("./js/platform/fileTransfer.js");
        files.Setup<string>("shareOrCopy", _ => true).SetResult("copied");
        await page.RenderAsync();

        await page.Cut.InvokeAsync(() => page.Cut.Instance.DeleteWaypoint(id));
        await page.Cut.InvokeAsync(() => page.Cut.Instance.WaypointEdit(id));
        await page.Cut.InvokeAsync(() => page.Cut.Instance.WaypointShare(id));

        await Assert.That(page.Told).Contains("MOB waypoint 'abcdef12' cannot be deleted (persistent history)");
        await Assert.That(page.Told).Contains("MOB waypoint 'abcdef12' cannot be edited (correlation preserved)");
        await Assert.That(files.Invocations["shareOrCopy"].Single().Arguments[0]).IsEqualTo("abcdef12");
    }
}
