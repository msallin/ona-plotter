using System.Net;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Routes;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Services.Routes;

/// <summary>A route is started at the waypoint the helm chose, straight from
/// the boat.</summary>
public class RouteStartTests
{
    private readonly CourseServer _server = new() { Boat = (47.15, 8.01) };

    public RouteStartTests() => _server.Store("r1", 47.0, 47.1, 47.2);

    private Task<RouteStartResult> StartAsync(int index) =>
        _server.Course.StartRouteAsync(new NavigationData(), new RouteLeg("r1", Reverse: false, index));

    [Test]
    public async Task At_The_First_Waypoint_The_Server_Starts_The_Leg_At_The_Boat_By_Itself()
    {
        var started = await StartAsync(0);

        await Assert.That((started.Course.Success, started.IsLegFromBoat)).IsEqualTo((true, true));
        await Assert.That(_server.Changes).IsEquivalentTo(["PUT activeRoute r1 0"]);
    }

    [Test]
    public async Task At_A_Later_Waypoint_The_Leg_Is_Started_Anew_At_The_Boat()
    {
        var started = await StartAsync(2);

        await Assert.That((started.Course.Success, started.IsLegFromBoat)).IsEqualTo((true, true));
        await Assert.That(_server.Changes).IsEquivalentTo(["PUT activeRoute r1 2", "PUT restart"], CollectionOrdering.Matching);
        await Assert.That((_server.Next, _server.Previous)).IsEqualTo(((47.2, 8.0), _server.Boat));
    }

    [Test]
    public async Task A_Leg_That_Cannot_Be_Started_Anew_Leaves_The_Route_Followed()
    {
        _server.Before = name => name == "PUT restart" ? new(HttpStatusCode.BadRequest) : null;

        var started = await StartAsync(2);

        await Assert.That((started.Course.Success, started.IsLegFromBoat)).IsEqualTo((true, false));
        await Assert.That(_server.ActiveId).IsEqualTo("r1");
    }

    [Test]
    public async Task A_Refused_Start_Touches_No_Leg()
    {
        _server.Store("other", 50, 51);
        _server.Follow("other", 1);
        _server.Before = name => name.StartsWith("PUT activeRoute") ? new(HttpStatusCode.Forbidden) : null;

        var started = await StartAsync(2);

        await Assert.That(started.Course.StatusCode).IsEqualTo(403);
        await Assert.That(_server.Changes).IsEmpty();
        await Assert.That((_server.ActiveId, _server.Index)).IsEqualTo(("other", 1));
    }

    [Test]
    public async Task A_Start_Whose_Answer_Was_Lost_Counts_When_The_Server_Is_On_It()
    {
        _server.Unanswered.Add("PUT activeRoute");
        await Assert.That((await StartAsync(2)).IsLegFromBoat).IsTrue();

        // This one never arrived: the course is the other route's.
        _server.Store("other", 50, 51);
        _server.Follow("other", 1);
        _server.Before = name => name.StartsWith("PUT activeRoute") ? throw new HttpRequestException("no link") : null;
        await Assert.That((await StartAsync(2)).Course.Success).IsFalse();
        await Assert.That((_server.Next, _server.Previous)).IsEqualTo(((51.0, 8.0), (50.0, 8.0)));
    }
}
