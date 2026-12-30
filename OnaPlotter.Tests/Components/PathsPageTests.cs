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
    private sealed class NoPaths : IPathApi
    {
        public Task<List<string>> GetAvailablePathsAsync(CancellationToken ct = default) =>
            Task.FromResult(new List<string>());
    }

    private sealed class Boat : IAsyncDisposable
    {
        private readonly BunitContext _ctx = new();

        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(TestClock.FixedUtcNow));
        public NavigationData Data { get; }
        public ResourceStore Resources { get; }

        public Boat()
        {
            var baseUrl = new FakeBaseUrl();
            var settings = new FakeSettings();
            var ais = TestAis.Store(Time);
            var notifications = new ServerNotificationStore();
            var radar = new RadarStateStore(Time, baseUrl);
            Data = new NavigationData(Time);
            var client = new SignalkClient(baseUrl, NullLoggerFactory.Instance, Data, new TrackBuffer(TimeProvider.System), ais,
                new HttpClient(), settings, notifications, TestAis.Atons(Time), radar, Time);
            Resources = new ResourceStore(new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(),
                new FakeRegionApi(), client, NullLogger<ResourceStore>.Instance, Time);
            _ctx.Services.AddSingleton(client);
            _ctx.Services.AddSingleton<IPathApi>(new NoPaths());
            _ctx.Services.AddSingleton(ais);
            _ctx.Services.AddSingleton(notifications);
            _ctx.Services.AddSingleton(Resources);
            _ctx.Services.AddSingleton(new WeatherForecastStore());
            _ctx.Services.AddSingleton(new TidalCurrentSource(new FakeCurrentsApi(), baseUrl, Time));
            _ctx.Services.AddSingleton<TimeProvider>(Time);
            _ctx.Services.AddSingleton(radar);
            _ctx.Services.AddSingleton(new RadarOverlayManager(new RadarOverlayManagerTests.FakeRadarApi(),
                new RadarOverlayManagerTests.FakeHost(), baseUrl, settings, radar, Time,
                NullLogger<RadarOverlayManager>.Instance, new RadarOverlayManagerTests.FakeTokens(null)));
        }

        public IRenderedComponent<Paths> Open() => _ctx.Render<Paths>();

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

    private static void Store(Boat boat, string id) =>
        boat.Resources.ApplyLocal(new SignalkWaypoint { Id = id, Name = id });
}
