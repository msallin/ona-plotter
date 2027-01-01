using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Weather;
using OnaPlotter.Utilities;
using OnaPlotter.Tests.Services.Radar;
using OnaPlotter.Tests.Services.Resources;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The Paths page as the helm reads it: what each row claims about its
/// path, and when the page follows the stores.
/// </summary>
public class PathsPageTests
{
    private sealed class ServerPaths(string[] paths) : IPathApi
    {
        public Task<List<string>> GetAvailablePathsAsync(CancellationToken ct = default) =>
            Task.FromResult(paths.ToList());
    }

    private sealed class Boat : IAsyncDisposable
    {
        private readonly BunitContext _ctx = new();

        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(TestClock.FixedUtcNow));
        public NavigationData Data { get; }
        public ResourceStore Resources { get; }
        public SignalkClient Client { get; }
        public WeatherForecastStore Weather { get; } = new();
        public FakeRouteApi Routes { get; } = new();
        public FakeNoteApi Notes { get; } = new();
        public FakeRegionApi Regions { get; } = new();

        public Boat(params string[] serverPaths)
        {
            var baseUrl = new FakeBaseUrl();
            var settings = new FakeSettings();
            var ais = TestAis.Store(Time);
            var notifications = new ServerNotificationStore(TestClock.New());
            var radar = new RadarStateStore(Time, baseUrl);
            Data = new NavigationData(Time);
            var client = Client = new SignalkClient(baseUrl, NullLoggerFactory.Instance, Data, new TrackBuffer(TestClock.New()), ais,
                new HttpClient(), settings, notifications, TestAis.Atons(Time), radar, Time, new FakeTokens());
            Resources = new ResourceStore(Routes, new FakeWaypointApi(), Notes, Regions, client, NullLogger<ResourceStore>.Instance, Time);
            _ctx.Services.AddSingleton(client);
            _ctx.Services.AddSingleton<IPathApi>(new ServerPaths(serverPaths));
            _ctx.Services.AddSingleton(ais);
            _ctx.Services.AddSingleton(notifications);
            _ctx.Services.AddSingleton(Resources);
            _ctx.Services.AddSingleton(Weather);
            _ctx.Services.AddSingleton(new TidalCurrentSource(new FakeCurrentsApi(), baseUrl, Time));
            _ctx.Services.AddSingleton<TimeProvider>(Time);
            _ctx.Services.AddSingleton(radar);
            _ctx.Services.AddSingleton(new RadarOverlayManager(new RadarOverlayManagerTests.FakeRadarApi(),
                new RadarOverlayManagerTests.FakeHost(), baseUrl, settings, radar, Time,
                NullLogger<RadarOverlayManager>.Instance, new FakeTokens()));
        }

        public IRenderedComponent<Paths> Open() => _ctx.Render<Paths>();

        public void Receive(string path, string value, string context = "vessels.self") => Client.ProcessMessage(
            $$"""{"context":"{{context}}","updates":[{"$source":"n2k.7","values":[{"path":"{{path}}","value":{{value}}}]}]}""");

        public async ValueTask DisposeAsync()
        {
            await Resources.DisposeAsync();
            await _ctx.DisposeAsync();
        }
    }

    private static IElement Row(IRenderedComponent<Paths> page, string path) =>
        page.FindAll(".paths-row").Single(r => r.QuerySelector(".paths-path")?.TextContent == path);

    private static string Title(IElement row) => row.QuerySelector(".paths-live")!.GetAttribute("title")!;

    private static string Value(IElement row) => row.QuerySelector(".paths-value")!.TextContent.Trim();

    [Test]
    [Arguments("/signalk/v1|v2/api/resources/* (REST)")]
    [Arguments("/signalk/v2/api/history/values")]
    [Arguments("/signalk/v2/api/history/_providers")]
    [Arguments("/signalk/v2/api/vessels/self/radars")]
    [Arguments("/signalk/v2/api/vessels/self/radars/{id}/capabilities")]
    [Arguments("/signalk/v2/api/vessels/self/radars/{id}/state")]
    [Arguments("/signalk/v2/api/vessels/self/radars/{id}/spokes")]
    public async Task ARowNobodyChecks_IsNeitherPublishedNorMissing(string path)
    {
        await using var boat = new Boat();
        var row = Row(boat.Open(), path);

        await Assert.That(Title(row)).IsEqualTo("Not checked here");
        await Assert.That(Value(row)).IsEqualTo("Not checked here");
        await Assert.That(row.ClassList).Contains("paths-row-unchecked");
        await Assert.That(row.QuerySelector(".paths-live")!.TextContent.Trim()).IsEqualTo("?");
    }

    [Test]
    public async Task TheLastFixOfADeadGps_IsShownAsLastReported_NotAsLive()
    {
        await using var boat = new Boat();
        boat.Data.ApplyPosition(54.5, 10.25);
        var page = boat.Open();
        var fresh = Row(page, "navigation.position");
        string fix = Value(fresh);
        await Assert.That(Title(fresh)).IsEqualTo("Published");
        await Assert.That(fix).DoesNotContain("last reported");

        boat.Time.Advance(TimeSpan.FromMinutes(2));
        boat.Data.RefreshFreshness();
        page.Render();

        var stale = Row(page, "navigation.position");
        await Assert.That(Value(stale)).IsEqualTo($"{fix} (last reported)");
        await Assert.That(Title(stale)).IsEqualTo("No current value");
        await Assert.That(stale.ClassList).Contains("paths-row-missing");
    }

    [Test]
    public async Task APilotsLastWord_IsNotShownAsLive()
    {
        await using var boat = new Boat();
        boat.Data.ApplyString(SkPaths.Steering.Autopilot.State, "auto", boat.Time.GetUtcNow().UtcTicks, "pilot");
        var page = boat.Open();
        await Assert.That(Value(Row(page, "steering.autopilot.state"))).IsEqualTo("auto");

        boat.Time.Advance(TimeSpan.FromMinutes(20));
        boat.Data.RefreshFreshness();
        page.Render();

        var row = Row(page, "steering.autopilot.state");
        await Assert.That(Value(row)).IsEqualTo("auto (last reported)");
        await Assert.That(Title(row)).IsEqualTo("No current value");
    }

    [Test]
    public async Task ABurstOfResources_RendersThePageOnce_AndShowsTheLastState()
    {
        await using var boat = new Boat();
        var page = boat.Open();
        Store(boat, "w0");
        int renders = page.RenderCount;

        for (int i = 1; i <= 50; i++) Store(boat, $"w{i}");
        await Assert.That(page.RenderCount).IsEqualTo(renders);

        boat.Time.Advance(TimeSpan.FromSeconds(1));
        page.WaitForState(() => Value(Row(page, "resources.waypoints.*")) == "51 cached");
        await Assert.That(page.RenderCount).IsEqualTo(renders + 1);
    }

    [Test]
    [Arguments("navigation.speedOverGround", "5", "9.72 kn")]
    [Arguments("navigation.speedThroughWater", "2", "3.89 kn")]
    [Arguments("navigation.courseOverGroundTrue", "1.5707963", "090.0°")]
    [Arguments("navigation.courseOverGroundMagnetic", "3.1415927", "180.0°")]
    [Arguments("navigation.headingTrue", "1.5707963", "090.0°")]
    [Arguments("navigation.headingMagnetic", "3.1415927", "180.0°")]
    [Arguments("navigation.headingTrue", "6.2824871", "000.0°")]
    [Arguments("navigation.anchor.currentRadius", "12.34", "12.3 m")]
    [Arguments("environment.depth.belowTransducer", "4.26", "4.3 m")]
    [Arguments("environment.wind.angleApparent", "1.5707963", "90.0°")]
    [Arguments("environment.wind.speedApparent", "5", "9.72 kn")]
    [Arguments("environment.wind.directionTrue", "3.1415927", "180.0°")]
    [Arguments("environment.wind.speedTrue", "5", "9.72 kn")]
    [Arguments("environment.wind.angleTrueWater", "1.5707963", "90.0°")]
    [Arguments("environment.sun", "\"Night\"", "night")]
    [Arguments("environment.tide.heightNow", "1.234", "1.23 m")]
    [Arguments("environment.tide.heightHigh", "3.5", "3.50 m")]
    [Arguments("environment.tide.heightLow", "0.4", "0.40 m")]
    [Arguments("environment.tide.timeHigh", "\"2026-05-01T14:30:00Z\"", "14:30Z")]
    [Arguments("environment.tide.timeLow", "\"2026-05-01T20:45:00Z\"", "20:45Z")]
    [Arguments("environment.tide.stationName", "\"Cuxhaven\"", "Cuxhaven")]
    [Arguments("environment.tide.stationName", "\"\"", "--")]
    [Arguments("environment.tide.stationDistance", "12000", "12 km")]
    [Arguments("navigation.course.activeRoute.href", "\"/resources/routes/3f2a\"", "3f2a")]
    [Arguments("navigation.course.activeRoute.href", "\"\"", "--")]
    [Arguments("navigation.course.calcValues.distance", "1500", "1500 m")]
    [Arguments("navigation.course.calcValues.bearingTrue", "1.5707963", "090.0°")]
    [Arguments("navigation.course.calcValues.timeToGo", "600", "10 min")]
    [Arguments("navigation.course.calcValues.velocityMadeGood", "5", "9.72 kn")]
    [Arguments("navigation.course.calcValues.crossTrackError", "25", "25 m")]
    [Arguments("navigation.course.calcValues.route.distance", "9000", "9000 m")]
    [Arguments("navigation.course.arrivalCircle", "100", "100 m")]
    [Arguments("navigation.course.autoAdvance", "\"perpendicular\"", "perpendicular")]
    [Arguments("steering.autopilot.state", "\"auto\"", "auto")]
    [Arguments("steering.autopilot.target.headingTrue", "1.5707963", "090.0°")]
    [Arguments("steering.autopilot.target.headingMagnetic", "3.1415927", "180.0°")]
    [Arguments("steering.autopilot.target.windAngleApparent", "0.7853982", "45.0°")]
    [Arguments("steering.rudderAngle", "0.0872665", "5.0°")]
    [Arguments("navigation.collisionAlerts.paused", "1", "1 (paused)")]
    public async Task ARowShowsWhatItsPathSent_InTheHelmsUnits(string path, string sent, string shown)
    {
        await using var boat = new Boat();
        boat.Receive(path, sent);

        await Assert.That(Value(Row(boat.Open(), path))).IsEqualTo(shown);
    }

    [Test]
    public async Task ThePositionAndTheAnchorPin_AreInDecimalDegrees_AsInTheServersBrowser()
    {
        await using var boat = new Boat();
        const string at = """{"latitude":54.5,"longitude":10.25}""";
        boat.Receive("navigation.position", at);
        boat.Receive("navigation.anchor.position", at);
        var page = boat.Open();
        string expected = CoordinateText.Position(54.5, 10.25, CoordinateFormat.Dd);

        await Assert.That(Value(Row(page, "navigation.position"))).IsEqualTo(expected);
        await Assert.That(Value(Row(page, "navigation.anchor.position"))).IsEqualTo(expected);
    }

    [Test]
    public async Task AnAnchorPinWithoutARadius_IsAWarning_NotAPublishedPath()
    {
        await using var boat = new Boat();
        boat.Receive("navigation.anchor.position", """{"latitude":54.5,"longitude":10.25}""");

        var row = Row(boat.Open(), "navigation.anchor.maxRadius");

        await Assert.That(Value(row)).IsEqualTo("not set - alarm not armed");
        await Assert.That(row.ClassList).Contains("paths-row-warn");
        await Assert.That(Title(row)).IsEqualTo("Not set - needs attention");
    }

    [Test]
    [Arguments(null, "2 extremes")]
    [Arguments("MLLW", "2 extremes, MLLW")]
    public async Task TheTidesResourceRow_CountsItsExtremes_AndNamesTheDatum(string? datum, string shown)
    {
        await using var boat = new Boat();
        TideExtreme low = new(TestClock.FixedUtcNow, 0.2, IsLow: true), high = new(TestClock.FixedUtcNow.AddHours(6), 3.1, IsLow: false);
        boat.Data.ApplyTideForecast(new TideForecast(datum, "Cuxhaven", [low, high]));

        await Assert.That(Value(Row(boat.Open(), SignalKUrls.TidesPath + " (REST)"))).IsEqualTo(shown);
    }

    [Test]
    [Arguments(1, "1 vessel live")]
    [Arguments(2, "2 vessels live")]
    public async Task TheAisRow_CountsTheVesselsHeard(int vessels, string shown)
    {
        await using var boat = new Boat();
        for (int i = 1; i <= vessels; i++)
            boat.Receive("navigation.speedOverGround", "2", $"vessels.urn:mrn:imo:mmsi:24400000{i}");

        await Assert.That(Value(Row(boat.Open(), "vessels.urn:mrn:imo:mmsi:* (bulk context)"))).IsEqualTo(shown);
    }

    [Test]
    public async Task TheRadarRows_ShowWhatTheStreamSaidOfEachRadar_AsItArrives()
    {
        await using var boat = new Boat();
        var page = boat.Open();

        boat.Receive("radars.nav0.controls.power", """{"value":2}""");
        boat.Receive("radars.nav0.controls.range", """{"value":1852}""");
        boat.Receive("radars.nav0.controls.antennaForward", """{"value":2.5}""");
        boat.Receive("radars.nav0.controls.antennaStarboard", """{"value":-1}""");
        await page.InvokeAsync(() => boat.Time.Advance(TimeSpan.FromSeconds(1)));

        string[] shown = [.. new[] { "power", "range", "antennaForward", "antennaStarboard" }
            .Select(c => Value(Row(page, $"radars.*.controls.{c}")))];
        await Assert.That(string.Join(" | ", shown)).IsEqualTo("nav0 transmit | nav0 1852 m | nav0 2.5 m | nav0 -1.0 m");
    }

    [Test]
    [Arguments("radars.nav0.targets.7", "(present)", "Published")]
    [Arguments("radars.nav0.controls.power", "--", "No current value")]
    public async Task TheRadarTargetsRow_IsPublished_OnceTheServerHasOne(string serverPath, string shown, string title)
    {
        await using var boat = new Boat("navigation.position", serverPath);

        var row = Row(boat.Open(), "radars.*.targets.*");

        await Assert.That(Value(row)).IsEqualTo(shown);
        await Assert.That(Title(row)).IsEqualTo(title);
    }

    [Test]
    public async Task TheResourceRows_CountWhatIsStored()
    {
        await using var boat = new Boat();
        var page = boat.Open();

        boat.Routes.Routes.Add(new SignalkRoute { Id = "r", Name = "r" });
        boat.Notes.Notes.Add(new SignalkNote { Id = "n", Title = "n" });
        boat.Regions.Regions.Add(new SignalkRegion { Id = "g", Name = "g" });
        await page.InvokeAsync(() => boat.Resources.RefreshAllAsync());
        boat.Time.Advance(TimeSpan.FromSeconds(1));

        page.WaitForAssertion(() =>
        {
            foreach (var kind in new[] { "routes", "notes", "regions" })
                if (Value(Row(page, $"resources.{kind}.*")) != "1 cached") throw new InvalidOperationException(kind);
        });
    }

    [Test]
    public async Task AWeatherChange_ShowsAtOnce_AndALeftPageFollowsNothing()
    {
        await using var boat = new Boat();
        var page = boat.Open();

        await page.InvokeAsync(() => boat.Weather.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo"));

        await Assert.That(Value(Row(page, SignalKUrls.WeatherProvidersPath))).IsEqualTo("OpenMeteo");
        int renders = page.RenderCount;
        await page.InvokeAsync(() => page.Instance.Dispose());
        boat.Weather.ApplyAvailability(WeatherAvailability.NoProvider, null);
        boat.Receive("environment.depth.belowTransducer", "3");
        Store(boat, "w");
        await page.InvokeAsync(() => boat.Time.Advance(TimeSpan.FromSeconds(1)));
        await Assert.That(page.RenderCount).IsEqualTo(renders);
    }

    [Test]
    [Arguments("belowtransducer", "environment.depth.belowTransducer")]
    [Arguments("Laylines", "environment.wind.directionTrue")]
    [Arguments("signalk-autopilot</code> (wind", "steering.autopilot.target.windAngleApparent")]
    public async Task TheFilter_KeepsTheMatchingRows_AndOnlyTheirGroups(string typed, string path)
    {
        await using var boat = new Boat();
        var page = boat.Open();

        page.Find("input[type=search]").Input(typed);

        await Assert.That(page.FindAll(".paths-path").Select(p => p.TextContent)).IsEquivalentTo([path]);
        await Assert.That(page.FindAll(".paths-table").Count).IsEqualTo(1);
    }

    [Test]
    public async Task TheFilter_ByAGroupsTitle_KeepsItsRows_AndABlankOneEverything()
    {
        await using var boat = new Boat();
        var page = boat.Open();
        int all = page.FindAll(".paths-path").Count;

        page.Find("input[type=search]").Input("vessel spec");
        await Assert.That(page.FindAll(".paths-path").Count).IsEqualTo(1);

        page.Find("input[type=search]").Input("  ");
        await Assert.That(page.FindAll(".paths-path").Count).IsEqualTo(all);
    }

    private static void Store(Boat boat, string id) =>
        boat.Resources.ApplyLocal(new SignalkWaypoint { Id = id, Name = id });
}
