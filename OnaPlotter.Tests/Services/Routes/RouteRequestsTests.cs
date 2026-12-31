using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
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
    private readonly FakeTimeProvider _time = new(TestClock.FixedUtcNow);
    private readonly CourseServer _server = new() { Boat = (47.15, 8.01) };

    public RouteRequestsTests()
    {
        _server.Store("r1", 47.0, 47.1, 47.2);
        _server.Store("other", 50, 51);
    }

    private static RoutePoints Saved(Plotter ona) => SavedRoutePoints.PointsOf(ona.Store.GetRoute("r1")!)!;

    private static Task<RouteStartResult> StartAsync(Plotter ona, int index) =>
        ona.Requests.StartAsync("r1", Saved(ona), index, SeenLeg.Of(ona.Client.Data));

    /// <summary>Another plotter puts a waypoint in before the ones there
    /// are.</summary>
    private void InsertFirst() => _server.Change("r1", Json(46.9, 47.0, 47.1, 47.2));

    private static JsonNode Json(params double[] latitudes)
    {
        var server = new CourseServer();
        server.Store("r1", latitudes);
        return server.Routes["r1"];
    }

    /// <summary>Runs <paramref name="act"/> when the server gets this request for
    /// the <paramref name="time"/>th time.</summary>
    private void On(string step, Func<HttpResponseMessage?> act, int time = 1)
    {
        int seen = 0;
        _server.Before = name => name.StartsWith(step, StringComparison.Ordinal) && ++seen == time ? act() : null;
    }

    private void On(string step, Action act) => On(step, () => { act(); return null; });

    /// <summary>The answer about the course is on its way when this happens and
    /// the stream tells it.</summary>
    private Func<HttpResponseMessage?> Overtaken(Action by) => () =>
    {
        var answer = _server.CourseNow();
        by();
        return answer;
    };

    private const string FromWp2 = "The leg to WP 3 starts at WP 2, not at the boat: the server did not start it anew";

    // --- Start --------------------------------------------------------------------------------

    [Test]
    public async Task A_Start_Without_Word_Of_The_Course_Sends_Nothing()
    {
        using var ona = await Plotter.OnAsync(_server);
        On("GET course", () => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var started = await StartAsync(ona, 0);

        await Assert.That(started.Course.Error).IsEqualTo("HTTP 500");
        await Assert.That(_server.Changes).IsEmpty();
    }

    [Test]
    public async Task At_The_First_Waypoint_The_Server_Starts_The_Leg_At_The_Boat_By_Itself()
    {
        using var ona = await Plotter.OnAsync(_server);

        var started = await StartAsync(ona, 0);

        await Assert.That((started.Course.Success, started.Warning)).IsEqualTo((true, null));
        await Assert.That(_server.Changes).IsEquivalentTo(["PUT activeRoute r1 0"]);
    }

    [Test]
    public async Task At_A_Later_Waypoint_The_Leg_Is_Started_Anew_At_The_Boat()
    {
        using var ona = await Plotter.OnAsync(_server);

        var started = await StartAsync(ona, 2);

        await Assert.That((started.Course.Success, started.Warning)).IsEqualTo((true, null));
        await Assert.That(_server.Changes).IsEquivalentTo(["PUT activeRoute r1 2", "PUT restart"], CollectionOrdering.Matching);
        await Assert.That((_server.Next, _server.Previous)).IsEqualTo(((47.2, 8.0), _server.Boat));
    }

    [Test]
    public async Task A_Leg_That_Cannot_Be_Started_Anew_Leaves_The_Route_Followed()
    {
        _server.Before = name => name == "PUT restart" ? new(HttpStatusCode.BadRequest) : null;

        using var ona = await Plotter.OnAsync(_server);

        var started = await StartAsync(ona, 2);

        await Assert.That((started.Course.Success, started.Warning)).IsEqualTo((true, FromWp2));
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
        await Assert.That(await StartAsync(ona, 2)).IsEqualTo(new RouteStartResult(ApiResult.Ok));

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
    [Arguments(false, "a go-to", false)]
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
    [Arguments("another route", RouteRequests.StartReplaced)]
    [Arguments("no answer", "The leg to WP 2 starts at WP 1, not at the boat: the server did not start it anew")]
    [Arguments("moved on", null)]
    [Arguments("ended", RouteRequests.StartReplaced)]
    [Arguments("untold", "The leg to WP 2 starts at WP 1, not at the boat: the server did not start it anew")]
    public async Task Only_The_Leg_That_Was_Started_Is_Started_Anew(string meanwhile, string? warning)
    {
        using var ona = await Plotter.OnAsync(_server);
        On("GET course", () =>
        {
            if (meanwhile is "no answer") return new(HttpStatusCode.InternalServerError);
            if (meanwhile is "untold") return Answer("""{"activeRoute":{"href":"/resources/routes/r1"}}""");
            if (meanwhile is "another route") _server.Follow("other", 1);
            else if (meanwhile is "ended") _server.Go(null);
            else _server.Step(2);
            return null;
        }, time: 2);

        var result = await StartAsync(ona, 1);

        await Assert.That((result.Course.Success, result.Warning)).IsEqualTo((true, warning));
        await Assert.That(_server.Changes).DoesNotContain("PUT restart");
    }

    /// <summary>The answer is of before, and the stream has told of it.</summary>
    [Test]
    [Arguments("another route", RouteRequests.StartReplaced)]
    [Arguments("moved on", null)]
    public async Task A_Leg_Told_To_Be_Another_Meanwhile_Is_Not_Started_Anew(string meanwhile, string? warning)
    {
        using var ona = await Plotter.OnAsync(_server);
        On("GET course", Overtaken(() => _ = meanwhile is "moved on" ? _server.Step(2) : _server.Follow("other", 1)), time: 2);

        var result = await StartAsync(ona, 1);

        await Assert.That((result.Course.Success, result.Warning)).IsEqualTo((true, warning));
        await Assert.That(_server.Changes).DoesNotContain("PUT restart");
    }

    /// <summary>There is no leg left to put right.</summary>
    [Test]
    public async Task A_Leg_Stopped_Right_After_The_Start_Is_Left_Without_A_Warning()
    {
        using var ona = await Plotter.OnAsync(_server);
        On("GET course", Overtaken(() => _ = ona.Stop.RequestStopAsync()), time: 2);

        var result = await StartAsync(ona, 1);

        await Assert.That(result).IsEqualTo(new RouteStartResult(ApiResult.Ok));
        await Assert.That(_server.Changes).DoesNotContain("PUT restart");
    }

    /// <summary>Nothing is to be sent, and yet the Stop counts.</summary>
    [Test]
    public async Task A_Step_To_Where_The_Server_Is_Already_Is_Refused_After_A_Stop()
    {
        _server.Follow("r1", 0);
        using var ona = await Plotter.OnAsync(_server);
        var seen = SeenLeg.Of(ona.Client.Data);
        On("GET course", Overtaken(() => _ = ona.Stop.RequestStopAsync()));

        await Assert.That((await ona.Requests.StepAsync(seen, 0)).Error).IsEqualTo(CourseWatch.Stopped);
    }

    [Test]
    [Arguments("{}")]
    [Arguments("""{"name":"r","feature":{"type":"Feature","geometry":{"type":"LineString","coordinates":[[8,47],[null,null]]}}}""")]
    public async Task A_Route_The_Server_Sends_Unreadable_Is_Not_Started(string sent)
    {
        using var ona = await Plotter.OnAsync(_server);
        var seen = Saved(ona);
        On("GET route", () => Answer(sent));

        var started = await ona.Requests.StartAsync("r1", seen, 0, SeenLeg.Of(ona.Client.Data));

        await Assert.That(started.Course.Error).IsEqualTo(RouteRequests.RouteChanged);
        await Assert.That(_server.Changes).IsEmpty();
    }

    [Test]
    public async Task A_Route_Changed_And_Changed_Back_Meanwhile_Is_Started()
    {
        using var ona = await Plotter.OnAsync(_server);
        On("GET course", () =>
        {
            _server.Change("r1", Json(47.0, 47.5, 47.2));
            _server.Change("r1", Json(47.0, 47.1, 47.2));
        });

        var started = await StartAsync(ona, 0);

        await Assert.That(started.Course.Success).IsTrue();
    }

    [Test]
    public async Task A_Server_That_Starts_At_The_First_Waypoint_Is_A_Warning()
    {
        var server = new CourseServer { StartsAtTheFirst = true };
        server.Store("r1", 47.0, 47.1, 47.2);
        using var ona = await Plotter.OnAsync(server);

        var started = await StartAsync(ona, 2);

        await Assert.That((started.Course.Success, started.Warning))
            .IsEqualTo((true, "The server started the route at WP 1, not at WP 3. Make WP 3 next"));
        await Assert.That(server.Changes).DoesNotContain("PUT restart");
    }

    // --- Any of them --------------------------------------------------------------------------------

    private void StoreCopy()
    {
        var route = Read("copy", _server.Routes["r1"]);
        _server.Change("copy", TemporaryRouteCopy.Of(route, RouteGeometry.Of(route).Value!.Coords, false, 1, 1, null));
    }

    private static async Task<ApiResult> SendAsync(Plotter ona, string request, RoutePoints seen, SeenLeg leg) => request switch
    {
        "start" => (await ona.Requests.StartAsync("other", SavedRoutePoints.PointsOf(ona.Store.GetRoute("other")!), 0, leg)).Course,
        "make next" => await ona.Requests.MakeNextAsync(seen, 2),
        "step" => await ona.Requests.StepAsync(leg, 2),
        _ => await ona.Requests.DeleteTemporaryAsync("copy"),
    };

    /// <summary>What the stream tells after the question was sent is newer than
    /// the answer, for a step that goes by the leg. A place the helm chose, or
    /// another route, stays what it is while the server moves the route on. And
    /// what the stream was only behind with is no news.</summary>
    [Test]
    [MatrixDataSource]
    public async Task A_Route_That_Moves_On_Meanwhile_Refuses_Only_A_Step(
        [Matrix("start", "make next", "step", "delete")] string request, [Matrix(true, false)] bool isBehind)
    {
        StoreCopy();
        _server.Follow("r1", 0);
        using var ona = await Plotter.OnAsync(_server);
        var seen = ona.Shown();
        int next = 0;
        if (isBehind)
        {
            _server.IsStreamBehind = true;
            _server.Step(next = 1);
            On("GET course", () => _server.IsStreamBehind = false);
        }
        else On("GET course", Overtaken(() => _server.Step(1)));

        var sent = await SendAsync(ona, request, seen, new(new("r1", false, next), null));

        bool isRefused = request is "step" && !isBehind;
        await Assert.That(sent.Error).IsEqualTo(isRefused ? RouteLegMoves.CourseChanged : null);
        await Assert.That(_server.Changes.Count).IsEqualTo(isRefused ? 0 : 1);
    }

    /// <summary>A request depends on a part of the course only: that part must be
    /// as the answer says.</summary>
    [Test]
    [Arguments("start", RouteLegMoves.CourseChanged)]
    [Arguments("make next", RouteLegMoves.CourseChanged)]
    [Arguments("delete", RouteRequests.Followed)]
    public async Task An_Answer_Overtaken_By_Another_Route_Is_Not_Acted_On(string request, string why)
    {
        StoreCopy();
        _server.Follow("r1", 0);
        using var ona = await Plotter.OnAsync(_server);
        var seen = ona.Shown();
        On("GET course", Overtaken(() => _server.Follow("copy", 1)));

        await Assert.That((await SendAsync(ona, request, seen, SeenLeg.Of(ona.Client.Data))).Error).IsEqualTo(why);
        await Assert.That(_server.Changes).IsEmpty();
    }

    /// <summary>The course was moved on and back: the stream stands where it stood
    /// at the question, and the answer is of the leg between.</summary>
    [Test]
    public async Task A_Course_Moved_On_And_Back_Is_Not_What_The_Answer_Says()
    {
        using var ona = await Plotter.OnAsync(_server);
        // The start lands, and the stream does not tell; then somebody stops.
        On("PUT activeRoute", () => { _server.IsStreamBehind = true; });
        var before = _server.Before!;
        int asked = 0;
        _server.Before = name => name is "GET course" && ++asked == 2
            ? Overtaken(() => { _server.Go(null); _server.IsStreamBehind = false; })() : before(name);

        await StartAsync(ona, 1);

        await Assert.That(_server.Changes).DoesNotContain("PUT restart");
    }

    // --- One after the other ---------------------------------------------------------------------------

    /// <summary>The helm taps twice: what was asked for last is what
    /// stays.</summary>
    [Test]
    public async Task A_Request_Waits_For_The_One_Before()
    {
        _server.Follow("r1", 0);
        using var ona = await Plotter.OnAsync(_server);
        var answered = new TaskCompletionSource();
        _server.Hold = name => name is "GET route r1" ? answered.Task : Task.CompletedTask;

        var first = ona.Requests.MakeNextAsync(ona.Shown(), 2);
        var second = ona.Requests.StartAsync("other", SavedRoutePoints.PointsOf(ona.Store.GetRoute("other")!), 0, SeenLeg.Of(ona.Client.Data));
        answered.SetResult();
        await Assert.That((await first).Success && (await second).Course.Success).IsTrue();

        await Assert.That(_server.Changes).IsEquivalentTo(["PUT pointIndex 2", "PUT activeRoute other 0"], CollectionOrdering.Matching);
    }

    /// <summary>The Stop does not wait, and nothing asked for before it sets a
    /// course after it.</summary>
    [Test]
    public async Task A_Stop_Ends_What_Was_Asked_For_Before()
    {
        _server.Follow("r1", 0);
        using var ona = await Plotter.OnAsync(_server);
        var answered = new TaskCompletionSource();
        _server.Hold = name => name is "GET route r1" ? answered.Task : Task.CompletedTask;
        var making = ona.Requests.MakeNextAsync(ona.Shown(), 2);
        var starting = ona.Requests.StartAsync("other", SavedRoutePoints.PointsOf(ona.Store.GetRoute("other")!), 0, SeenLeg.Of(ona.Client.Data));

        await ona.Stop.RequestStopAsync();
        answered.SetResult();

        await Assert.That((await making).Success).IsFalse();
        await Assert.That((await starting).Course.Error).IsEqualTo(CourseWatch.Stopped);
        await Assert.That(_server.Changes).IsEquivalentTo(["DELETE course"]);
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

        var made = await ona.Requests.MakeNextAsync(seen, 2);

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

        await Assert.That((await ona.Requests.MakeNextAsync(seen, 2)).Success).IsTrue();
        await Assert.That(_server.Next).IsEqualTo((47.0, 8.0));
    }

    /// <summary>The answer to the move is lost, and the server is on the
    /// waypoint.</summary>
    [Test]
    public async Task A_Move_Whose_Answer_Was_Lost_Counts_When_The_Server_Is_There()
    {
        _server.Follow("r1", 0);
        using var ona = await Plotter.OnAsync(_server);
        _server.Unanswered.Add("PUT pointIndex");

        await Assert.That((await ona.Requests.MakeNextAsync(ona.Shown(), 2)).Success).IsTrue();
    }

    // --- Undo of a Stop ---------------------------------------------------------------------------

    /// <summary>Stops, lets something happen, and takes the stop back.</summary>
    private async Task<RouteStartResult> StopAndUndoAsync(Plotter ona, Action meanwhile)
    {
        await ona.Stop.RequestStopAsync();
        _time.Advance(StopNavigationFlow.ClearSettle);
        await Assert.That(ona.Stop.StopInProgress).IsFalse();
        _server.Changes.Clear();
        meanwhile();
        return await ona.Stop.UndoAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Stopped_Route_Comes_Back_On_Its_Leg(bool reverse)
    {
        _server.Follow("r1", 2, reverse);
        using var ona = await Plotter.OnAsync(_server, _time);
        var before = (_server.State, _server.Reverse);

        await Assert.That((await StopAndUndoAsync(ona, () => { })).Course.Success).IsTrue();

        await Assert.That((_server.State, _server.Reverse)).IsEqualTo(before);
    }

    /// <summary>The points the stop saw are those of the other direction by
    /// then.</summary>
    [Test]
    public async Task A_Route_Turned_Round_While_It_Is_Stopped_Comes_Back_Turned()
    {
        _server.Follow("r1", 1);
        using var ona = await Plotter.OnAsync(_server, _time);
        // The clear is taken and has not landed.
        On("DELETE course", () => new HttpResponseMessage(HttpStatusCode.OK));
        await ona.Stop.RequestStopAsync();
        _server.Follow("r1", 1, reverse: true);
        _server.Go(null);
        _time.Advance(StopNavigationFlow.ClearSettle);

        await Assert.That((await ona.Stop.UndoAsync()).Course.Success).IsTrue();

        await Assert.That((_server.ActiveId, _server.Index, _server.Reverse)).IsEqualTo(("r1", 1, true));
    }

    /// <summary>The server would start the leg at the waypoint before: another
    /// line than the helm steered.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Stopped_Leg_That_Began_At_The_Boat_Begins_There_Again(bool reverse)
    {
        _server.Follow("r1", 2, reverse);
        _server.Restart();
        using var ona = await Plotter.OnAsync(_server, _time);

        var undone = await StopAndUndoAsync(ona, () => _server.Boat = (47.16, 8.02));

        await Assert.That(undone).IsEqualTo(new RouteStartResult(ApiResult.Ok));
        await Assert.That(_server.State).IsEqualTo(("r1", 2, reverse ? (47.0, 8.0) : (47.2, 8.0), (47.16, 8.02)));
    }

    [Test]
    public async Task A_Stopped_Leg_That_Cannot_Begin_At_The_Boat_Again_Is_A_Warning()
    {
        _server.Follow("r1", 2);
        _server.Restart();
        using var ona = await Plotter.OnAsync(_server, _time);
        _server.Before = name => name == "PUT restart" ? new(HttpStatusCode.BadRequest) : null;

        var undone = await StopAndUndoAsync(ona, () => { });

        await Assert.That((undone.Course.Success, undone.Warning)).IsEqualTo((true, FromWp2));
        await Assert.That(_server.ActiveId).IsEqualTo("r1");
    }

    /// <summary>Without a word of where the leg began, or on the first, there is
    /// nothing to put right.</summary>
    [Test]
    [Arguments(2, false)]
    [Arguments(0, true)]
    public async Task A_Stopped_Leg_Is_Not_Started_Anew_Without_Need(int index, bool tellsStart)
    {
        var server = new CourseServer { Boat = (47.15, 8.01), TellsNoStart = !tellsStart };
        server.Store("r1", 47.0, 47.1, 47.2);
        server.Follow("r1", index);
        server.Restart();
        using var ona = await Plotter.OnAsync(server, _time);

        var undone = await StopAndUndoAsync(ona, () => { });

        await Assert.That(undone).IsEqualTo(new RouteStartResult(ApiResult.Ok));
        await Assert.That(server.Changes).DoesNotContain("PUT restart");
    }

    [Test]
    public async Task A_Route_Brought_Back_Whose_Answer_Was_Lost_Counts_When_The_Server_Is_On_It()
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server, _time);
        _server.Unanswered.Add("PUT activeRoute");

        await Assert.That((await StopAndUndoAsync(ona, () => { })).Course.Success).IsTrue();
    }

    [Test]
    public async Task A_Stopped_Go_To_Comes_Back_But_Not_Over_Another_Course()
    {
        _server.Go((48.0, 8.0));
        using var ona = await Plotter.OnAsync(_server, _time);

        await Assert.That((await StopAndUndoAsync(ona, () => { })).Course.Success).IsTrue();
        await Assert.That(_server.Next).IsEqualTo((48.0, 8.0));
        // Set again elsewhere meanwhile: there is nothing to do.
        await Assert.That((await StopAndUndoAsync(ona, () => _server.Go((48.0, 8.0)))).Course.Success).IsTrue();

        await Assert.That((await StopAndUndoAsync(ona, () => _server.Go((49.0, 8.0)))).Course.Error).IsEqualTo(RouteRequests.ResumedOtherPoint);
        await Assert.That(_server.Next).IsEqualTo((49.0, 8.0));
    }

    /// <summary>Of a longer or turned route the leg would be another; a course
    /// that somebody set since is not to be lost without a word.</summary>
    [Test]
    [Arguments("another route", RouteRequests.ResumedOther)]
    [Arguments("a go-to", RouteRequests.ResumedOther)]
    [Arguments("the route, on another leg", RouteRequests.ResumedOther)]
    [Arguments("a go-to while the server is asked", RouteRequests.ResumedOther)]
    [Arguments("changed", RouteRequests.ResumedChanged)]
    [Arguments("changed unheard", RouteRequests.ResumedChanged)]
    [Arguments("changed while it is read", RouteRequests.ResumedChanged)]
    [Arguments("removed", "the route is not on the server any more")]
    public async Task A_Stopped_Route_Does_Not_Come_Back_Over_What_Was_Done_Since(string meanwhile, string why)
    {
        _server.Follow("r1", 1);
        using var ona = await Plotter.OnAsync(_server, _time);
        (string?, int, (double, double)?, (double, double)?) meant = default;

        var undone = await StopAndUndoAsync(ona, () =>
        {
            switch (meanwhile)
            {
                case "another route": _server.Follow("other", 1); break;
                case "a go-to": _server.Go((48.0, 8.0)); break;
                case "the route, on another leg": _server.Follow("r1", 2); break;
                case "a go-to while the server is asked":
                    On("GET course", Overtaken(() => { _server.Go((48.0, 8.0)); meant = _server.State; }));
                    return;
                case "changed": InsertFirst(); break;
                case "changed unheard": _server.Routes["r1"] = Json(46.9, 47.1, 47.2); break;
                case "changed while it is read": On("GET route", ChangedAfterTheAnswer); break;
                default: _server.Change("r1", null); break;
            }
            meant = _server.State;
        });

        await Assert.That(undone.Course.Error).IsEqualTo(why);
        await Assert.That(_server.State).IsEqualTo(meant);
        await Assert.That(_server.Changes).IsEmpty();
    }

    [Test]
    public async Task A_Stopped_Route_That_Is_Followed_Again_Already_Is_Left_Alone()
    {
        _server.Follow("r1", 1);
        using var ona = await Plotter.OnAsync(_server, _time);

        await Assert.That((await StopAndUndoAsync(ona, () => _server.Follow("r1", 1))).Course.Success).IsTrue();
        await Assert.That(_server.Changes).IsEmpty();
    }

    /// <summary>A stop that did not see the route's points knows its leg by
    /// the place of the waypoint.</summary>
    [Test]
    [Arguments(1, 47.1, true)]
    [Arguments(1, 47.15, false)]
    [Arguments(0, 47.0, true)]
    [Arguments(-1, 47.0, false)]
    [Arguments(3, 47.2, false)]
    public async Task Without_The_Points_Seen_A_Route_Comes_Back_Only_To_The_Same_Waypoint(int index, double lat, bool comesBack)
    {
        using var ona = await Plotter.OnAsync(_server);

        var resumed = await ona.Requests.ResumeAsync(new StoppedCourse("r1", index, false, lat, 8.0));

        await Assert.That(resumed.Course.Error).IsEqualTo(comesBack ? null : RouteRequests.ResumedChanged);
        await Assert.That(_server.ActiveId).IsEqualTo(comesBack ? "r1" : null);
    }

    [Test]
    public async Task Without_Word_Of_The_Course_Nothing_Comes_Back()
    {
        using var ona = await Plotter.OnAsync(_server);
        On("GET course", () => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var resumed = await ona.Requests.ResumeAsync(new StoppedCourse(null, null, false, 48.0, 8.0));

        await Assert.That(resumed.Course.Error).IsEqualTo("HTTP 500");
        await Assert.That(_server.Changes).IsEmpty();
    }

    // --- Delete -----------------------------------------------------------------------------------

    /// <summary>Its course would be stuck at its next waypoint.</summary>
    [Test]
    [Arguments("followed", RouteRequests.Followed)]
    [Arguments("followed, as the stream tells", RouteRequests.Followed)]
    [Arguments("no answer", null)]
    [Arguments("", null)]
    public async Task A_Route_Is_Not_Deleted_While_It_Is_Followed(string course, string? why)
    {
        using var ona = await Plotter.OnAsync(_server);
        if (course.StartsWith("followed")) _server.Follow("r1", 1);
        if (course is "followed") ona.Client.Data.ClearCourse();
        else if (course is not "") On("GET course", () => new(HttpStatusCode.InternalServerError));

        var deleted = await ona.Requests.DeleteAsync("r1");

        await Assert.That((deleted.Error, deleted.IsOutcomeUnknown)).IsEqualTo((why, false));
        await Assert.That(_server.Routes.ContainsKey("r1")).IsEqualTo(why is not null);
    }

    /// <summary>A Stop does not keep a route, nor does another course set
    /// while the server is asked.</summary>
    [Test]
    [Arguments("a stop", false)]
    [Arguments("a stop", true)]
    [Arguments("another course", false)]
    public async Task A_Route_Nobody_Follows_Is_Deleted_Whatever_Else_Happens(string meanwhile, bool temporary)
    {
        if (temporary) StoreCopy();
        string id = temporary ? "copy" : "r1";
        using var ona = await Plotter.OnAsync(_server);
        On("GET course", Overtaken(() =>
            _ = meanwhile is "a stop" ? (object)ona.Stop.RequestStopAsync() : _server.Follow("other", 1)));

        var deleted = temporary ? await ona.Requests.DeleteTemporaryAsync(id) : await ona.Requests.DeleteAsync(id);

        await Assert.That((deleted.Error, _server.Routes.ContainsKey(id))).IsEqualTo((null, false));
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

    [Test]
    [Arguments(HttpStatusCode.InternalServerError, "", "HTTP 500")]
    [Arguments(HttpStatusCode.BadRequest, """{"error":""}""", "the server did not send the route")]
    public async Task A_Temporary_Route_That_Cannot_Be_Read_Is_Not_Deleted(HttpStatusCode status, string body, string why)
    {
        StoreCopy();
        using var ona = await Plotter.OnAsync(_server);
        On("GET route", () => new HttpResponseMessage(status) { Content = new StringContent(body) });

        await Assert.That((await ona.Requests.DeleteTemporaryAsync("copy")).Error).IsEqualTo(why);
        await Assert.That(_server.Changes).IsEmpty();
    }

    private static HttpResponseMessage Answer(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static SignalkRoute Read(string id, JsonNode route) =>
        ResourceNormalizer.Route(id, ResourceNormalizer.ReadRoute(System.Text.Json.JsonElement.Parse(route.ToJsonString()))!)!;
}
