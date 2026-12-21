using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;
using OnaPlotter.Tests.Services.Resources;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Resources page rename (a row's Edit button): the prompt edits the name
/// only, so everything else the resource carries must reach the API
/// unchanged. Signal K replaces the whole resource on PUT, so a
/// description the page does not pass on is a description deleted.
/// </summary>
public class ResourcesRenameTests
{
    [Test]
    public async Task WaypointRename_KeepsTheDescription()
    {
        // The helm renames "WPT 14:02" to "Anchorage"; the note written on
        // the waypoint must survive the rename.
        var waypoints = new FakeWaypointApi();
        waypoints.Waypoints.Add(new SignalkWaypoint
        {
            Id = "wp1", Name = "WPT 14:02", Description = "Sand, 6 m, good holding",
            Latitude = 47.4, Longitude = 8.5,
        });
        using var f = new Fixture(waypoints, new FakeNoteApi(), "Anchorage");
        var cut = await f.RenderAsync();

        cut.FindAll(".resources-tabs button").Single(b => b.TextContent.Contains("Waypoints")).Click();
        cut.FindAll("button").Single(b => b.TextContent == "Edit").Click();

        await Assert.That(waypoints.Updates.Count).IsEqualTo(1);
        await Assert.That(waypoints.Updates[0].Waypoint.Id).IsEqualTo("wp1");
        await Assert.That(waypoints.Updates[0].Name).IsEqualTo("Anchorage");
        await Assert.That(waypoints.Updates[0].Description).IsEqualTo("Sand, 6 m, good holding");
    }

    [Test]
    public async Task NoteRename_KeepsTheDescription()
    {
        var notes = new FakeNoteApi();
        notes.Notes.Add(new SignalkNote
        {
            Id = "n1", Title = "Fuel", Description = "Diesel until 18:00",
            Position = new NotePosition { Latitude = 47.4, Longitude = 8.5 },
        });
        using var f = new Fixture(new FakeWaypointApi(), notes, "Fuel dock");
        var cut = await f.RenderAsync();

        cut.FindAll(".resources-tabs button").Single(b => b.TextContent.Contains("Notes")).Click();
        cut.FindAll("button").Single(b => b.TextContent == "Edit").Click();

        await Assert.That(notes.Updates.Count).IsEqualTo(1);
        await Assert.That(notes.Updates[0].Title).IsEqualTo("Fuel dock");
        await Assert.That(notes.Updates[0].Description).IsEqualTo("Diesel until 18:00");
    }

    /// <summary>The Resources page over the shared resource fakes, with the
    /// rename prompt answering <c>promptAnswer</c>.</summary>
    private sealed class Fixture : IDisposable
    {
        private readonly BunitContext _ctx = new();
        private readonly ResourceStore _store;

        public Fixture(IWaypointApi waypoints, INoteApi notes, string promptAnswer)
        {
            _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            var settings = new FakeSettings();
            var client = new SignalkClient(
                baseUrl: new FakeBaseUrl(),
                loggerFactory: NullLoggerFactory.Instance,
                data: new NavigationData(),
                track: new TrackBuffer(),
                ais: new AisStore(),
                http: new HttpClient(),
                settings: settings,
                serverNotifs: new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(),
                atons: new AtonStore(),
                radarState: new OnaPlotter.Services.Radar.RadarStateStore(TimeProvider.System),
                time: TimeProvider.System);
            var routes = new FakeRouteApi();
            var regions = new FakeRegionApi();
            _store = new ResourceStore(routes, waypoints, notes, regions, client, NullLogger<ResourceStore>.Instance);
            _ctx.Services.AddSingleton<IRouteApi>(routes);
            _ctx.Services.AddSingleton(waypoints);
            _ctx.Services.AddSingleton(notes);
            _ctx.Services.AddSingleton<IRegionApi>(regions);
            _ctx.Services.AddSingleton(new StopNavigationFlow(new NoCourseApi(), client, _ => { }, TimeProvider.System));
            _ctx.Services.AddSingleton<IToastService>(new ToastService());
            _ctx.Services.AddSingleton(client);
            _ctx.Services.AddSingleton(_store);
            _ctx.Services.AddSingleton<IAppSettings>(settings);
            _ctx.Services.AddSingleton<IConfirmationService>(new FakeConfirmationService { AutoPromptValue = promptAnswer });
        }

        public async Task<IRenderedComponent<Resources>> RenderAsync()
        {
            await _store.RefreshAllAsync();
            return _ctx.Render<Resources>();
        }

        public void Dispose() => _ctx.Dispose();
    }

    /// <summary>The page's Stop button is not under test.</summary>
    private sealed class NoCourseApi : ICourseApi
    {
        public Task<ApiResult> ClearAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetDestinationAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetDestinationPositionAsync(double lat, double lon, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetActiveRouteAsync(string routeId, int p = 0, bool r = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> AdvanceActiveRouteAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetPointIndexAsync(int p, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
