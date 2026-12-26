using System.Net;
using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.Routes;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Services.Routes;

/// <summary>A route is started at the waypoint the helm chose, straight from
/// the boat; one it chose becomes the next; a temporary one is deleted. What the
/// helm saw must still be so when the request leaves, whatever another plotter
/// did meanwhile.</summary>
public class RouteRequestsTests
{
    private readonly CourseServer _server = new() { Boat = (47.15, 8.01) };

    public RouteRequestsTests()
    {
        _server.Store("r1", 47.0, 47.1, 47.2);
        _server.Store("other", 50, 51);
    }

    private static RoutePoints Saved(Plotter ona) => RouteShape.PointsOf(ona.Store.GetRoute("r1")!)!;

    private static Task<RouteStartResult> StartAsync(Plotter ona, int index) =>
        ona.Requests.StartAsync("r1", Saved(ona), index, SeenCourse.Of(ona.Client.Data));

    /// <summary>Another plotter puts a waypoint in before the ones there
    /// are.</summary>
    private void InsertFirst() => _server.Change("r1", Json(46.9, 47.0, 47.1, 47.2));

    private static JsonNode Json(params double[] latitudes)
    {
        var server = new CourseServer();
        server.Store("r1", latitudes);
        return server.Routes["r1"];
    }

    /// <summary>Runs <paramref name="act"/> once, when the server gets this
    /// request.</summary>
    private void On(string step, Func<HttpResponseMessage?> act)
    {
        bool isDone = false;
        _server.Before = name =>
        {
            if (isDone || !name.StartsWith(step, StringComparison.Ordinal)) return null;
            isDone = true;
            return act();
        };
    }

    private void On(string step, Action act) => On(step, () => { act(); return null; });

    // --- Start --------------------------------------------------------------------------------

    [Test]
    public async Task At_The_First_Waypoint_The_Server_Starts_The_Leg_At_The_Boat_By_Itself()
    {
        using var ona = await Plotter.OnAsync(_server);

        var started = await StartAsync(ona, 0);

        await Assert.That((started.Course.Success, started.IsLegFromBoat)).IsEqualTo((true, true));
        await Assert.That(_server.Changes).IsEquivalentTo(["PUT activeRoute r1 0"]);
    }

    [Test]
    public async Task At_A_Later_Waypoint_The_Leg_Is_Started_Anew_At_The_Boat()
    {
        using var ona = await Plotter.OnAsync(_server);

        var started = await StartAsync(ona, 2);

        await Assert.That((started.Course.Success, started.IsLegFromBoat)).IsEqualTo((true, true));
        await Assert.That(_server.Changes).IsEquivalentTo(["PUT activeRoute r1 2", "PUT restart"], CollectionOrdering.Matching);
        await Assert.That((_server.Next, _server.Previous)).IsEqualTo(((47.2, 8.0), _server.Boat));
    }

    [Test]
    public async Task A_Leg_That_Cannot_Be_Started_Anew_Leaves_The_Route_Followed()
    {
        _server.Before = name => name == "PUT restart" ? new(HttpStatusCode.BadRequest) : null;

        using var ona = await Plotter.OnAsync(_server);

        var started = await StartAsync(ona, 2);

        await Assert.That((started.Course.Success, started.IsLegFromBoat)).IsEqualTo((true, false));
        await Assert.That(_server.ActiveId).IsEqualTo("r1");
    }

    [Test]
    public async Task A_Refused_Start_Touches_No_Leg()
    {
        _server.Follow("other", 1);
        _server.Before = name => name.StartsWith("PUT activeRoute") ? new(HttpStatusCode.Forbidden) : null;

        using var ona = await Plotter.OnAsync(_server);

        var started = await StartAsync(ona, 2);

        await Assert.That(started.Course.StatusCode).IsEqualTo(403);
        await Assert.That(_server.Changes).IsEmpty();
        await Assert.That((_server.ActiveId, _server.Index)).IsEqualTo(("other", 1));
    }

    [Test]
    public async Task A_Start_Whose_Answer_Was_Lost_Counts_When_The_Server_Is_On_It()
    {
        using var ona = await Plotter.OnAsync(_server);
        _server.Unanswered.Add("PUT activeRoute");
        await Assert.That((await StartAsync(ona, 2)).IsLegFromBoat).IsTrue();

        // This one never arrived: the course is the other route's.
        _server.Follow("other", 1);
        _server.Before = name => name.StartsWith("PUT activeRoute") ? throw new HttpRequestException("no link") : null;
        await Assert.That((await StartAsync(ona, 2)).Course.Success).IsFalse();
        await Assert.That((_server.Next, _server.Previous)).IsEqualTo(((51.0, 8.0), (50.0, 8.0)));
    }

    public enum When { Unheard, DuringTheRead, AfterTheRead }

    /// <summary>The number is another place in the changed route. The server's
    /// own version counts where the stream has not told it, and the stream's where
    /// the answer is the older one.</summary>
    [Test]
    [Arguments(When.Unheard)]
    [Arguments(When.DuringTheRead)]
    public async Task A_Route_That_Was_Changed_Is_Not_Started_At_That_Number(When when)
    {
        using var ona = await Plotter.OnAsync(_server);
        if (when is When.Unheard) _server.Routes["r1"] = Json(46.9, 47.0, 47.1, 47.2);
        else On("GET route", ChangedAfterTheAnswer);

        var started = await StartAsync(ona, 2);

        await Assert.That(started.Course.Error).IsEqualTo(RouteRequests.RouteChanged);
        await Assert.That(_server.Changes).IsEmpty();
    }

    private HttpResponseMessage ChangedAfterTheAnswer()
    {
        var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_server.Routes["r1"].ToJsonString()) };
        InsertFirst();
        return answer;
    }

    /// <summary>The helm agreed to replace the course there was, or to start with
    /// none.</summary>
    [Test]
    [Arguments(true, "another route", false)]
    [Arguments(false, "another route", false)]
    [Arguments(true, "a go-to", false)]
    [Arguments(true, "its end", true)]
    [Arguments(true, "its next leg", true)]
    public async Task Another_Course_Set_Meanwhile_Is_Not_Replaced(bool followed, string meanwhile, bool starts)
    {
        _server.Store("third", 50, 51);
        if (followed) _server.Follow("other", 0);
        using var ona = await Plotter.OnAsync(_server);
        On("GET route", () =>
        {
            switch (meanwhile)
            {
                case "another route": _server.Follow("third", 1); break;
                case "a go-to": _server.Go((48.0, 8.0)); break;
                case "its end": _server.Go(null); break;
                default: _server.Step(1); break;
            }
        });

        var started = await StartAsync(ona, 0);

        await Assert.That(started.Course.Error).IsEqualTo(starts ? null : RouteLegMoves.CourseChanged);
        await Assert.That(_server.ActiveId == "r1").IsEqualTo(starts);
    }

    /// <summary>A leg is started anew whosever it is.</summary>
    [Test]
    [Arguments("another route", false)]
    [Arguments("no answer", true)]
    [Arguments("moved on", true)]
    public async Task Only_The_Leg_That_Was_Started_Is_Started_Anew(string meanwhile, bool started)
    {
        using var ona = await Plotter.OnAsync(_server);
        On("GET course", () =>
        {
            if (meanwhile is "no answer") return new(HttpStatusCode.InternalServerError);
            if (meanwhile is "another route") _server.Follow("other", 1);
            else _server.Step(2);
            return null;
        });

        var result = await StartAsync(ona, 1);

        await Assert.That((result.Course.Success, result.IsLegFromBoat)).IsEqualTo((started, meanwhile is "moved on"));
        await Assert.That(_server.Changes).DoesNotContain("PUT restart");
    }

    // --- Make next ------------------------------------------------------------------------------

    [Test]
    [Arguments(When.Unheard)]
    [Arguments(When.DuringTheRead)]
    [Arguments(When.AfterTheRead)]
    public async Task A_Waypoint_Of_A_Route_That_Was_Changed_Does_Not_Become_The_Next(When when)
    {
        _server.Follow("r1", 0);
        using var ona = await Plotter.OnAsync(_server);
        var seen = ona.Shown();
        if (when is When.Unheard) _server.Routes["r1"] = Json(47.0, 47.05, 47.1, 47.2);
        else if (when is When.DuringTheRead) On("GET route", ChangedAfterTheAnswer);
        // The leg is the same: a waypoint is put in after it.
        else On("GET course", () => _server.Change("r1", Json(47.0, 47.05, 47.1, 47.2)));

        var made = await ona.Requests.MakeNextAsync(seen, seen.Next, 2);

        await Assert.That(made.Error).IsNotNull();
        await Assert.That(_server.Changes).IsEmpty();
        await Assert.That(_server.Index).IsEqualTo(0);
    }

    [Test]
    public async Task A_Waypoint_Of_The_Route_The_Helm_Saw_Becomes_The_Next()
    {
        _server.Follow("r1", 0, reverse: true);
        using var ona = await Plotter.OnAsync(_server);
        var seen = ona.Shown();

        await Assert.That((await ona.Requests.MakeNextAsync(seen, seen.Next, 2)).Success).IsTrue();
        await Assert.That(_server.Next).IsEqualTo((47.0, 8.0));
    }

    // --- Delete a temporary route ----------------------------------------------------------------

    [Test]
    [Arguments("followed", RouteRequests.Followed)]
    [Arguments("kept", RouteRequests.Ordinary)]
    [Arguments("kept unheard", RouteRequests.Ordinary)]
    [Arguments("being kept", RouteRequests.Ordinary)]
    [Arguments("no answer", "HTTP 500")]
    [Arguments("", null)]
    public async Task A_Temporary_Route_Is_Deleted_Only_While_It_Is_One_And_Not_Followed(string meanwhile, string? why)
    {
        var route = Read("copy", _server.Routes["r1"]);
        _server.Change("copy", TemporaryRouteCopy.Of(route, RouteGeometry.Of(route).Value!.Coords, false, 1, 1, null));
        using var ona = await Plotter.OnAsync(_server);
        var ordinary = Json(47.0, 47.1);
        Task? keeping = null;
        if (meanwhile is "kept unheard") _server.Routes["copy"] = ordinary;
        On("GET course", () =>
        {
            switch (meanwhile)
            {
                case "followed": _server.Follow("copy", 1); break;
                case "kept": _server.Change("copy", ordinary); break;
                case "being kept":
                    // Its request is on the way.
                    _server.Hold = name => name.StartsWith("PUT route") ? new TaskCompletionSource().Task : Task.CompletedTask;
                    keeping = ona.Store.UpdateRouteAsync("copy", RouteChanges.Keep);
                    break;
                case "no answer": return new(HttpStatusCode.InternalServerError);
            }
            return null;
        });

        var deleted = await ona.Requests.DeleteTemporaryAsync("copy");

        await Assert.That((deleted.Error, deleted.IsOutcomeUnknown)).IsEqualTo((why, false));
        await Assert.That(_server.Routes.ContainsKey("copy")).IsEqualTo(why is not null);
        await Assert.That(keeping?.IsCompleted ?? false).IsFalse();
    }

    private static SignalkRoute Read(string id, JsonNode route) =>
        ResourceNormalizer.Route(id, ResourceNormalizer.Read<SignalkRoute>(System.Text.Json.JsonElement.Parse(route.ToJsonString()))!)!;
}
