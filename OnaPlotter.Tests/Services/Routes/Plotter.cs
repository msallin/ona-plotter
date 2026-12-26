using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.Routes;
using OnaPlotter.Tests.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Routes;

/// <summary>One plotter on a <see cref="CourseServer"/>: what this app has
/// running to end a route early and to clear up afterwards.</summary>
internal sealed class Plotter : IDisposable
{
    private readonly CourseServer _server;

    private Plotter(CourseServer server, FakeTimeProvider time)
    {
        _server = server;
        Client = server.Join();
        Store = new ResourceStore(server.RouteApi, new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            Client, NullLogger<ResourceStore>.Instance, time);
        Queue = new CourseQueue(server.Course, Client);
        Stop = new StopNavigationFlow(Queue, Client, Warnings.Add, time);
        Requests = new RouteRequests(Queue, server.RouteApi, Store, Client);
        End = new RouteEndFlow(Queue, Requests, Store, Client, Stop);
        Sweeper = new TemporaryRouteSweeper(Client, Requests, Store, time,
            NullLogger<TemporaryRouteSweeper>.Instance);
    }

    public static async Task<Plotter> OnAsync(CourseServer server, FakeTimeProvider? time = null)
    {
        var plotter = new Plotter(server, time ?? new FakeTimeProvider(TestClock.FixedUtcNow));
        await plotter.Store.RefreshAllAsync();
        await plotter.Sweeper.StartAsync(CancellationToken.None);
        return plotter;
    }

    public FakeSignalkClient Client { get; }
    public ResourceStore Store { get; }
    public StopNavigationFlow Stop { get; }
    public CourseQueue Queue { get; }
    public RouteRequests Requests { get; }
    public RouteEndFlow End { get; }
    public TemporaryRouteSweeper Sweeper { get; }
    public List<string> Warnings { get; } = [];

    /// <summary>The active route as this plotter shows it now.</summary>
    public RoutePoints Shown()
    {
        var leg = RouteLeg.Of(Client.Data);
        var coords = RouteProgress.InTravelOrder(RouteShape.Of(Store.GetRoute(leg.RouteId)!).Line, leg.Reverse);
        return new(leg.RouteId, coords, RouteProgress.AlongMeters(coords), null, leg.Index, leg.Reverse);
    }

    /// <summary>The helm ends the route shown at a waypoint.</summary>
    public Task<RouteEndResult> EndAtAsync(int index) => End.EndAtAsync(Shown(), index);

    public void Dispose()
    {
        Sweeper.Dispose();
        Stop.Dispose();
    }
}
