using System.Net;
using System.Text.Json;
using Bunit;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// What the Map page does when its chart engine loses the GPU context, stops
/// getting tiles or fails: what it draws again, what the helm is told, and
/// that an open edit is never cut off.
/// </summary>
public class MapPageEngineResetTests
{
    private const string Self = "vessels.self";
    private const string Restarting = "Chart tiles stopped loading: restarting the chart";
    private const string RestartsAfterEdit = "Chart tiles stopped loading: the chart restarts once you finish editing";
    private const string Stopped = "Chart tiles stopped loading";

    private static SignalkRoute Route(string id)
    {
        var route = JsonSerializer.Deserialize<SignalkRoute>("""
            {"name":"Coast","feature":{"type":"Feature","properties":{},
             "geometry":{"type":"LineString","coordinates":[[8.0,47.0],[8.1,47.1],[8.2,47.0]]}}}
            """)!;
        route.Id = id;
        return route;
    }

    private static Task<MapPageFixture> GlPageAsync()
    {
        var page = new MapPageFixture();
        page.Routes.Routes.Add(Route("r1"));
        return page.RenderAsync();
    }

    private static List<string> Messages(MapPageFixture page) => [.. page.Toasts.Active.Select(t => t.Message)];

    // Everything the page can put on the chart, one of each.
    private static async Task<MapPageFixture> FullLeafletPageAsync()
    {
        var page = new MapPageFixture(MapEngineKind.Leaflet);
        page.Routes.Routes.AddRange([Route("saved"), Route("active")]);
        page.Waypoints.Waypoints.Add(new() { Id = "w1", Name = "Buoy", Latitude = 47, Longitude = 8 });
        page.Waypoints.Waypoints.Add(new() { Id = "m1", Name = "MOB", Latitude = 47, Longitude = 8, IsMob = true, IsMobActive = true });
        page.Notes.Notes.Add(new() { Id = "n1", Title = "Reef", Position = new() { Latitude = 47, Longitude = 8 } });
        page.Regions.Regions.Add(new() { Id = "g1", Name = "Ground", OuterRings = [[[47, 8], [47.1, 8], [47.1, 8.1], [47, 8]]] });
        page.Charts.Add(new() { Identifier = "c1", Name = "Chart", Type = "tilelayer", Format = "png", TilemapUrl = "/t/{z}/{x}/{y}" });
        page.Settings.EnabledChartIds = new HashSet<string> { "c1" };
        page.Settings.EnabledRouteIds = new HashSet<string> { "saved" };
        page.Settings.ServerTrackVisible = true;
        page.Settings.MarinePoiFuelEnabled = true;
        page.Track.Points =
        [
            new(TestClock.FixedUtcNow, 47, 8, 1, null, null, null, null, null, null),
            new(TestClock.FixedUtcNow, 47.1, 8, 1, null, null, null, null, null, null),
        ];
        await page.RenderAsync();
        await page.ReceiveAsync("vessels.urn:mrn:imo:mmsi:123456789", ("navigation.position", """{"latitude":47.01,"longitude":8}"""));
        await page.ReceiveAsync("atons.urn:mrn:imo:mmsi:992111234", ("navigation.position", """{"latitude":47.01,"longitude":8}"""));
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""),
            ("navigation.course.activeRoute", """{"href":"/resources/routes/active","pointIndex":0,"pointTotal":3,"reverse":false}"""));
        await page.ToggleLayerAsync("Misc", "Rain radar", true);
        // All of it is on the chart, the AIS targets with their next push.
        await page.Until(() =>
        {
            page.Time.Advance(TimeSpan.FromSeconds(1));
            return new[] { "setActiveRoute", "setWeatherOverlay", "updateAisTargets" }.All(page.LeafletCalls.ContainsKey);
        });
        return page;
    }

    // Ways an edit is opened and ended without a save.
    private static async Task OpenEditAsync(MapPageFixture page, string edit)
    {
        switch (edit)
        {
            case "route":
                await page.Cut.InvokeAsync(() => page.Cut.Instance.EditRouteById("r1"));
                break;
            case "region":
                await page.OpenContextMenuAsync();
                await page.ClickAsync("Add Region");
                await page.ClickAsync("Polygon");
                await page.ClickAsync("Start drawing");
                break;
            case "measure":
                await page.ClickAsync("Measure distance + bearing (D)", ".map-controls");
                break;
            case "waypoint dialog":
                await page.OpenContextMenuAsync();
                await page.ClickAsync("Create Waypoint");
                break;
            case "region dialog":
                await page.OpenContextMenuAsync();
                await page.ClickAsync("Add Region");
                break;
            case "anchor" or "anchor panel":
                await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""),
                    ("navigation.anchor.position", """{"latitude":47,"longitude":8}"""), ("navigation.anchor.maxRadius", "30"));
                await page.Until(() => page.Cut.FindAll(".anchor-panel-tappable").Count == 1);
                await page.Cut.Find(".anchor-panel-tappable").ClickAsync(new());
                await page.Cut.Find(".anchor-edit-move").ClickAsync(new());
                break;
        }
    }

    private static Task EndEditAsync(MapPageFixture page, string edit) => edit switch
    {
        "measure" => page.ClickAsync("Measure distance + bearing (D)", ".map-controls"),
        "anchor" => page.Cut.Find(".anchor-edit-move").ClickAsync(new()),
        "waypoint dialog" or "region dialog" => page.ClickAsync("Cancel", ".waypoint-dialog"),
        "anchor panel" => page.ClickAsync("Close", ".anchor-edit-bar"),
        _ => page.ClickAsync("Cancel", ".route-edit-bar"),
    };

    private static async Task StallAsync(MapPageFixture page)
    {
        page.Health.RaiseTilesStalled();
        // The page answers on its dispatcher.
        await page.Cut.InvokeAsync(() => { });
    }

    private static async Task FailEngineAsync(MapPageFixture page)
    {
        page.Bridge.Events!.OnRendererFailed(page.Bridge.Clock);
        await page.Cut.InvokeAsync(() => { });
    }

    private static bool SaysTheChartStopped(MapPageFixture page) =>
        page.Toasts.Active.Any(t => t is { Message: EngineFallbackHold.HeldMessage, Level: ToastLevel.Error, IsPinned: true });

    private static async Task ReloadsOnceAsync(MapPageFixture page)
    {
        await page.Until(() => page.Reloads.Count > 0);
        page.Cut.Render();
        await page.Cut.InvokeAsync(() => { });
        await Assert.That(page.Reloads).Count().IsEqualTo(1);
        await Assert.That(page.Reloads[0]).EndsWith("mapEngine=leaflet&engineFailed=1");
        await Assert.That(Messages(page)).DoesNotContain(EngineFallbackHold.HeldMessage);
    }

    [Test]
    public async Task A_Restored_Context_Draws_Everything_On_The_Chart_Once_More()
    {
        await using var page = await FullLeafletPageAsync();
        var drawn = new Dictionary<string, int>
        {
            ["addWaypointMarker"] = 2, ["addNoteMarker"] = 1, ["addRegion"] = 1, ["updateRoute"] = 1, ["setActiveRoute"] = 1,
            ["updateAisTargets"] = 1, ["setAtons"] = 1, ["applyFrame"] = 1, ["setServerTrack"] = 1, ["addChartLayer"] = 1,
            ["setMarinePoisVisible"] = 1, ["setWeatherOverlay"] = 1,
            // The display settings.
            ["setFollow"] = 1, ["setMapOrientation"] = 1, ["setShipLinesVisible"] = 1, ["setHarborMode"] = 1,
            ["setCogVectorMinutes"] = 1, ["setRadarRangeRings"] = 1, ["setDistanceRings"] = 1, ["setRadarUseWireBearing"] = 1,
            ["setRadarClutterFilter"] = 1, ["setRadarBearingCorrection"] = 1, ["setAtonsVisible"] = 1, ["setAisLabelsVisible"] = 1,
            ["setChartFilter"] = 1,
        };
        var before = await page.Cut.InvokeAsync(() => page.LeafletCalls);

        page.Health.RaiseContextLost();
        page.Health.RaiseContextRestored();
        page.PassDataTick();

        Dictionary<string, int> now = [];
        int Again(string call) => now.GetValueOrDefault(call) - before.GetValueOrDefault(call);
        await page.Until(() =>
        {
            now = page.LeafletCalls;
            return Again("applyFrame") > 0 && Again("setChartLayerOrder") > 0;
        });
        await Assert.That(drawn.Keys.ToDictionary(k => k, Again)).IsEquivalentTo(drawn);
        await Assert.That(Messages(page)).IsEmpty();
    }

    [Test]
    public async Task The_Relative_Plot_Stands_In_While_The_Context_Is_Lost()
    {
        await using var page = await GlPageAsync();
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""));
        string? Plot() => page.Cut.Find("[data-ona-relative-plot]").GetAttribute("data-ona-relative-plot");
        bool IsMarked() => page.Cut.FindAll(".map-container.chart-engine-lost").Count == 1;
        await Assert.That((Plot(), IsMarked())).IsEqualTo(("hidden", false));

        page.Bridge.LoseContext();
        await page.Until(() => Plot() == "shown" && IsMarked());

        page.Bridge.RestoreContext();
        await page.Until(() => Plot() == "hidden" && !IsMarked());
        await Assert.That(Messages(page)).IsEmpty();
    }

    [Test]
    public async Task A_Tile_Stall_Restarts_The_Chart_And_Says_So()
    {
        await using var page = await GlPageAsync();

        await StallAsync(page);

        await Assert.That(page.Bridge.Reinits).IsEqualTo(1);
        await Assert.That(page.Toasts.Active.Select(t => (t.Message, t.Level))).IsEquivalentTo([(Restarting, ToastLevel.Warning)]);
    }

    [Test]
    public async Task A_Tile_Stall_Without_A_Server_Is_Left_Alone()
    {
        await using var page = await GlPageAsync();
        page.Signalk.MarkConnectionClosed();

        await StallAsync(page);

        await Assert.That(page.Bridge.Reinits).IsEqualTo(0);
        await Assert.That(Messages(page)).IsEmpty();
    }

    [Test]
    public async Task An_Engine_That_Cannot_Restart_Is_Told_Once()
    {
        await using var page = await new MapPageFixture(MapEngineKind.Leaflet).RenderAsync();

        await StallAsync(page);
        await Assert.That(page.Toasts.Active.Select(t => (t.Message, t.Level))).IsEquivalentTo([(Stopped, ToastLevel.Warning)]);

        page.Toasts.Dismiss(page.Toasts.Active[0].Id);
        await StallAsync(page);
        await Assert.That(Messages(page)).IsEmpty();
    }

    [Test]
    [Arguments("route")]
    [Arguments("region")]
    [Arguments("measure")]
    [Arguments("anchor")]
    public async Task The_Restart_Waits_For_The_Open_Edit_And_Runs_Once(string edit)
    {
        await using var page = await GlPageAsync();
        await OpenEditAsync(page, edit);

        await StallAsync(page);
        page.Cut.Render();
        await Assert.That(page.Bridge.Reinits).IsEqualTo(0);
        await Assert.That(page.Toasts.Active.Select(t => (t.Message, t.Level)))
            .IsEquivalentTo([(RestartsAfterEdit, ToastLevel.Warning)]);

        await EndEditAsync(page, edit);
        await page.Until(() => page.Bridge.Reinits > 0);
        page.Cut.Render();
        await Assert.That(page.Bridge.Reinits).IsEqualTo(1);
        await Assert.That(Messages(page).Count(m => m == Restarting)).IsEqualTo(1);
    }

    // A measurement is drawn again in a moment; a chart is not to wait for it.
    [Test]
    [Arguments(null)]
    [Arguments("measure")]
    public async Task A_Failed_Engine_Is_Replaced_At_Once_When_No_Work_Is_Lost(string? edit)
    {
        await using var page = await GlPageAsync();
        if (edit is not null) await OpenEditAsync(page, edit);

        await FailEngineAsync(page);

        await ReloadsOnceAsync(page);
    }

    [Test]
    public async Task What_Opens_Just_Before_The_Reload_Still_Holds_It()
    {
        await using var page = await GlPageAsync();

        await page.Cut.InvokeAsync(() =>
        {
            page.Bridge.Events!.OnRendererFailed(page.Bridge.Clock);
            // Runs once the server has answered and the page let the reload go.
            SynchronizationContext.Current!.Post(_ => page.Confirmations.IsPending = true, null);
        });

        await page.Until(() => SaysTheChartStopped(page) || page.Reloads.Count > 0);
        await Assert.That(page.Reloads).IsEmpty();

        page.Confirmations.IsPending = false;
        page.Cut.Render();
        await ReloadsOnceAsync(page);
    }

    [Test]
    [Arguments("route")]
    [Arguments("region")]
    [Arguments("waypoint dialog")]
    [Arguments("region dialog")]
    [Arguments("anchor panel")]
    public async Task A_Failed_Engine_Is_Replaced_Once_The_Edit_Is_Discarded(string edit)
    {
        await using var page = await GlPageAsync();
        await OpenEditAsync(page, edit);

        await FailEngineAsync(page);
        page.Cut.Render();
        await Assert.That(SaysTheChartStopped(page)).IsTrue();
        await Assert.That(page.Reloads).IsEmpty();

        await EndEditAsync(page, edit);
        await ReloadsOnceAsync(page);
    }

    [Test]
    public async Task A_Route_Edit_Goes_On_And_Is_Saved_Before_The_Failed_Engine_Is_Replaced()
    {
        await using var page = await GlPageAsync();
        var answer = new TaskCompletionSource();
        string? saved = null;
        page.Routes.UpdateHook = changes => { saved = changes.Name; return answer.Task; };
        await OpenEditAsync(page, "route");
        await FailEngineAsync(page);

        await page.Cut.Find("[aria-label='Route name']").InputAsync(new() { Value = "Harbour" });
        var save = page.ClickAsync("Save route", ".route-edit-bar");
        await page.Until(() => saved is not null);
        await Assert.That(saved).IsEqualTo("Harbour");
        await Assert.That(page.Reloads).IsEmpty();
        await Assert.That(SaysTheChartStopped(page)).IsTrue();

        answer.SetResult();
        await save;
        await ReloadsOnceAsync(page);
    }

    /// <summary>The position or the radius is written; raising writes an empty position.</summary>
    private static bool IsAnchorWrite(HttpRequestMessage request) =>
        request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.Contains("/navigation/anchor/");

    private static HttpResponseMessage Done() =>
        new(HttpStatusCode.OK) { Content = new StringContent("""{"state":"COMPLETED","statusCode":200}""") };

    [Test]
    [Arguments("region")]
    [Arguments("waypoint")]
    [Arguments("anchor")]
    public async Task A_Write_Under_Way_Is_Not_Cut_Off_By_The_Reload(string write)
    {
        await using var page = await GlPageAsync();
        var answer = new TaskCompletionSource();
        bool isSent = false;
        Task Answer() { isSent = true; return answer.Task; }
        page.Regions.CircleHook = Answer;
        page.Waypoints.BeforeCreate = Answer;
        page.Answer = request => IsAnchorWrite(request) ? Raised() : null;
        async Task<HttpResponseMessage> Raised() { await Answer(); return Done(); }
        Task save;
        switch (write)
        {
            case "region":
                await page.OpenContextMenuAsync();
                await page.ClickAsync("Add Region");
                await page.ClickAsync("Circle");
                save = page.ClickAsync("Save", ".waypoint-dialog");
                break;
            case "waypoint":
                await page.OpenContextMenuAsync();
                await page.ClickAsync("Create Waypoint");
                save = page.ClickAsync("Save", ".waypoint-dialog");
                break;
            default:
                await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""),
                    ("navigation.anchor.position", """{"latitude":47,"longitude":8}"""), ("navigation.anchor.maxRadius", "30"));
                await page.Until(() => page.Cut.FindAll("button[title='Raise anchor (A)']").Count == 1);
                await page.ClickAsync("Raise anchor (A)");
                save = page.Cut.Find(".map-controls button[title='Tap again to raise anchor']").ClickAsync(new());
                break;
        }
        await page.Until(() => isSent);

        await FailEngineAsync(page);
        await Assert.That(SaysTheChartStopped(page)).IsTrue();
        await Assert.That(page.Reloads).IsEmpty();

        answer.SetResult();
        await save;
        // A raise is through once the stream shows it.
        if (write == "anchor")
        {
            await page.ReceiveAsync(Self, ("navigation.anchor.position", "null"));
            await page.Until(() => page.Cut.FindAll("button[title='Raise anchor (A)']").Count == 0);
            page.Time.Advance(TimeSpan.FromSeconds(9));
        }
        await ReloadsOnceAsync(page);
    }

    // The warning when the drop's position never comes would be lost.
    [Test]
    public async Task A_Drop_To_Be_Confirmed_Holds_The_Reload_Only_While_The_Link_Is_Up()
    {
        await using var page = await GlPageAsync();
        page.Answer = request =>
            IsAnchorWrite(request) ? Task.FromResult(Done())
            : request.RequestUri!.AbsolutePath.EndsWith("dropAnchor")
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("connection reset"))
                : null;
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""));
        await page.ClickAsync("Drop anchor (A)");
        await page.ClickAsync("Drop", ".anchor-edit-bar");
        await page.Until(() => page.Cut.FindAll(".anchor-edit-bar").Count == 0);

        await FailEngineAsync(page);
        await Assert.That(SaysTheChartStopped(page)).IsTrue();
        await Assert.That(page.Reloads).IsEmpty();

        page.Signalk.MarkConnectionClosed();
        page.Cut.Render();
        await ReloadsOnceAsync(page);
    }

    [Test]
    public async Task A_Raise_To_Be_Confirmed_Holds_The_Reload_Until_Its_Wait_Ends_Also_On_A_Silent_Link()
    {
        await using var page = await GlPageAsync();
        page.Answer = request => IsAnchorWrite(request) ? Task.FromResult(Done()) : null;
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""),
            ("navigation.anchor.position", """{"latitude":47,"longitude":8}"""), ("navigation.anchor.maxRadius", "30"));
        await page.Until(() => page.Cut.FindAll("button[title='Raise anchor (A)']").Count == 1);
        await page.ClickAsync("Raise anchor (A)");
        await page.ClickElementAsync(".map-controls button[title='Tap again to raise anchor']");

        await FailEngineAsync(page);
        await Assert.That(SaysTheChartStopped(page)).IsTrue();
        await Assert.That(page.Reloads).IsEmpty();

        page.Time.Advance(TimeSpan.FromSeconds(6));
        await page.Until(() => page.Toasts.Active.Any(t => t.Message.EndsWith("still anchored")));
        page.Time.Advance(TimeSpan.FromSeconds(3));
        await Assert.That(page.Reloads).IsEmpty();
        page.Time.Advance(TimeSpan.FromSeconds(6));
        await ReloadsOnceAsync(page);
    }

    [Test]
    public async Task A_Discarded_Route_Draft_Is_Gone_Before_The_Failed_Engine_Is_Replaced()
    {
        await using var page = await GlPageAsync();
        var gone = new TaskCompletionSource();
        bool isRemoving = false;
        await OpenEditAsync(page, "route");
        await page.Cut.Find("[aria-label='Route name']").InputAsync(new() { Value = "Harbour" });
        // A save that failed leaves the draft in the storage.
        page.Routes.UpdateHook = _ => throw new HttpRequestException("no server");
        await page.ClickAsync("Save route", ".route-edit-bar");
        await Assert.That(page.Storage.Values.Any(v => v.Value.Contains("Harbour"))).IsTrue();
        page.Storage.RemoveHook = _ => { isRemoving = true; return gone.Task; };
        await FailEngineAsync(page);

        var cancel = page.ClickAsync("Cancel", ".route-edit-bar");
        await page.Until(() => isRemoving && page.Cut.FindAll(".route-edit-bar").Count == 0);
        page.Cut.Render();
        await Assert.That(page.Reloads).IsEmpty();
        await Assert.That(SaysTheChartStopped(page)).IsTrue();

        gone.SetResult();
        await cancel;
        await ReloadsOnceAsync(page);
        await Assert.That(page.Storage.Values.Any(v => v.Value.Contains("Harbour"))).IsFalse();
    }
}
