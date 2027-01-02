using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Utilities;
using OnaPlotter.Tests.Services.Routes;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The Map page while the chart engine still loads, which can take long on a
/// tablet: what only a chart can do says so, and what the helm sets meanwhile
/// holds once the chart is there.
/// </summary>
public class MapPageBeforeChartTests
{
    private const string NotReady = "The chart is not ready yet; try again in a moment";
    private const string Vessel = "vessels.urn:mrn:imo:mmsi:211000001";

    /// <summary>The page as it is until <paramref name="engine"/>
    /// completes.</summary>
    private static async Task<MapPageFixture> OpenAsync(TaskCompletionSource engine, CourseServer? course = null)
    {
        var page = new MapPageFixture(keepsResources: course is not null) { EngineGate = engine.Task };
        if (course is not null)
        {
            foreach (var (id, route) in course.Routes) page.Kept("routes").Server[id] = route.DeepClone();
            page.Answer = r => r.RequestUri!.AbsolutePath.Contains("/navigation/course")
                ? course.Http.SendAsync(new(r.Method, r.RequestUri) { Content = r.Content }) : null;
        }
        page.Settings.FollowBoat = false;
        page.Waypoints.Waypoints.Add(new() { Id = "w1", Name = "Buoy", Latitude = 47, Longitude = 8 });
        page.Notes.Notes.Add(new() { Id = "n1", Title = "Reef", Position = new() { Latitude = 47, Longitude = 8 } });
        await page.OpenAsync();
        await page.SendAsync(Vessel, ("navigation.position", """{"latitude":48,"longitude":7.85}"""));
        return page;
    }

    [Test]
    [Arguments("Centre on boat (one-shot; doesn't engage Follow)")]
    [Arguments("Fit track (T)")]
    [Arguments("Add waypoint at chart centre")]
    [Arguments("Add note at chart centre")]
    [Arguments("Add region at chart centre")]
    [Arguments("a waypoint of the Layers panel")]
    [Arguments("a note of the Layers panel")]
    [Arguments("a vessel of the Layers panel")]
    [Arguments("the rain radar")]
    [Arguments("Drop anchor (A)")]
    [Arguments("the key of the anchor")]
    public async Task What_Only_A_Chart_Can_Do_Says_That_It_Is_Not_There_Yet(string what)
    {
        var engine = new TaskCompletionSource();
        await using var page = await OpenAsync(engine);

        switch (what)
        {
            case "a waypoint of the Layers panel":
                await page.ClickInLayersAsync("Waypoints", "Buoy", "Centre the chart on this waypoint");
                break;
            case "a note of the Layers panel":
                await page.ClickInLayersAsync("Notes", "Reef", "Centre the chart on this note");
                break;
            case "a vessel of the Layers panel":
                await page.ClickAsync("Layers panel");
                await page.Cut.InvokeAsync(() => page.Cut.FindComponent<LayersPanel>().Instance.OnFocusVessel.InvokeAsync(Vessel));
                break;
            case "the rain radar":
                await page.ToggleLayerAsync("Weather", "Rain radar", true);
                await Assert.That(page.Cut.FindAll(".rain-radar-opacity-row")).IsEmpty();
                break;
            case "the key of the anchor":
                await page.Cut.InvokeAsync(() => page.Cut.Instance.OnKeyShortcut("a"));
                break;
            default:
                if (what.StartsWith("Add")) await page.ClickElementAsync(".ctrl-btn[title^='More']");
                await page.ClickAsync(what);
                break;
        }

        await Assert.That(page.Told).IsEquivalentTo([NotReady]);
        await Assert.That(page.Cut.FindAll(".pin-dialog, .region-dialog, .anchor-edit-bar")).IsEmpty();
        engine.SetResult();
        await page.ReadyAsync();
    }

    [Test]
    public async Task What_The_Helm_Sets_Meanwhile_Holds_Once_The_Chart_Is_There()
    {
        var engine = new TaskCompletionSource();
        await using var page = await OpenAsync(engine);

        await page.ToggleLayerAsync("Own ship", "Ship track", true);
        await page.Cut.InvokeAsync(() => page.Cut.Find("select[aria-label='Ship track duration']").ChangeAsync(new() { Value = "3d" }));
        await page.Cut.InvokeAsync(() => page.Cut.Find("select[aria-label='Ship track sampling resolution']").ChangeAsync(new() { Value = "5m" }));
        await page.ToggleLayerAsync("Own ship", "Within current view", true);
        await page.ToggleLayerAsync("Own ship", "Show laylines", false);
        page.PassDataTick();
        await page.ToggleLayerAsync("Weather", "Forecast on route waypoints", false);
        await page.ToggleLayerAsync("Weather", "Wind forecast", true);
        await page.ToggleLayerAsync("Weather", "Tidal current", true);
        await Assert.That(Forecasts()).IsEqualTo((true, true));
        await page.Cut.InvokeAsync(() => page.Cut.FindAll(".section-toggle").Single(h => h.TextContent.Contains("Charts")).ClickAsync(new()));
        await page.Cut.InvokeAsync(() => page.Cut.Find("input[aria-label='Chart contrast']").InputAsync(new() { Value = "120" }));
        await page.Cut.InvokeAsync(() => page.Cut.Find("input[aria-label='Chart contrast']").ChangeAsync(new() { Value = "120" }));
        await page.ClickAsync("Follow boat (F)", ".map-controls");
        engine.SetResult();
        await page.ReadyAsync();

        var panel = page.Cut.FindComponent<LayersPanel>().Instance;
        await Assert.That((panel.ServerTrackVisible, panel.ServerTrackDuration, panel.ServerTrackResolution, panel.ServerTrackWithinBounds))
            .IsEqualTo((true, "3d", "5m", true));
        await Assert.That((panel.LaylinesVisible, panel.RouteForecastLabels)).IsEqualTo((false, false));
        await Assert.That(Forecasts()).IsEqualTo((true, true));
        await Assert.That((bool)page.LastCall("SetFollow")![0]!).IsTrue();
        await Assert.That(page.LastCall("SetChartFilter")!).IsEquivalentTo(new object?[] { new ChartFilter(120, 100, 100) });
        await Assert.That(page.Told).DoesNotContain(NotReady);

        (bool Wind, bool Current) Forecasts()
        {
            var layers = page.Cut.FindComponent<LayersPanel>().Instance;
            return (layers.WindForecastVisible, layers.TidalCurrentVisible);
        }
    }

    [Test]
    public async Task The_Routes_Switched_On_Off_Or_Deleted_Meanwhile_Are_So_Once_The_Chart_Is_There()
    {
        var engine = new TaskCompletionSource();
        var course = new CourseServer();
        foreach (var id in new[] { "on", "off", "deleted" }) course.Store(id, 47.0, 47.1);
        await using var page = await OpenAsync(engine, course);
        await page.Settings.SetEnabledRoutesAsync(["off", "deleted"]);

        await page.ToggleLayerAsync("Routes", "Route on", true);
        await page.ToggleLayerAsync("Routes", "Route off", false);
        await page.Cut.InvokeAsync(() => page.Cut.Instance.DeleteRouteById("deleted", isTemporary: false));

        await Assert.That(page.Settings.EnabledRouteIds).IsEquivalentTo(["on"]);
        engine.SetResult();
        await page.ReadyAsync();
        await Assert.That(page.Log.Where(c => c.Function == "UpdateRoute").Select(c => c.Arguments[0])).IsEquivalentTo(new object?[] { "on" });
        await Assert.That(page.Told).DoesNotContain(NotReady);
    }

    [Test]
    public async Task A_Route_Started_Meanwhile_Is_Drawn_Once_The_Chart_Is_There()
    {
        var engine = new TaskCompletionSource();
        var course = new CourseServer();
        course.Store("r1", 47.0, 47.1);
        await using var page = await OpenAsync(engine, course);

        await page.ClickInLayersAsync("Routes", "Route r1", "Navigate this route");

        await Assert.That(course.ActiveId).IsEqualTo("r1");
        await Assert.That(page.Told).IsEquivalentTo(["Navigating route 'Route r1'"]);
        await page.SendAsync("vessels.self",
            ("navigation.course.activeRoute", """{"href":"/resources/routes/r1","pointIndex":0,"pointTotal":2,"reverse":false}"""));
        engine.SetResult();
        await page.ReadyAsync();
        await page.Until(() => page.LastCall("SetActiveRoute")?[2] is "r1");
    }

    [Test]
    public async Task Harbor_Mode_Shows_Its_Chip_And_Is_Switched_Off_By_It()
    {
        var engine = new TaskCompletionSource();
        await using var page = await OpenAsync(engine);
        await page.ClickElementAsync(".ctrl-btn[title^='More']");
        await page.ClickElementAsync(".ctrl-more-item[title^='Harbour mode']");
        await Assert.That(page.Settings.HarborMode).IsTrue();

        await page.ClickElementAsync(".harbor-chip");

        await Assert.That(page.Settings.HarborMode).IsFalse();
        await Assert.That(page.Cut.FindAll(".harbor-chip")).IsEmpty();
        engine.SetResult();
        await page.ReadyAsync();
    }
}
