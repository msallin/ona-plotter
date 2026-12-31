using System.Net;
using System.Text.Json.Nodes;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Routes;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Services.Routes;

/// <summary>
/// The active route ends early at the waypoint the helm chose. Whatever happens
/// on the way, the boat has a course throughout, to the waypoint it headed for,
/// the waypoints keep their numbers, and the stored route is never written. What the copy holds is in
/// TemporaryRouteCopyTests.
/// </summary>
public class RouteEndFlowTests
{
    private readonly CourseServer _server = new() { Boat = (47.05, 8.02), ArrivalCircle = 77 };
    private readonly string _stored;

    // Out along 8 E and back by the same waypoints, to the start.
    public RouteEndFlowTests()
    {
        _server.Store("r1", 47.0, 47.1, 47.2, 47.3, 47.2, 47.1, 47.0);
        _stored = _server.Routes["r1"].ToJsonString();
    }

    private string? CopyId => _server.Routes.Keys.SingleOrDefault(id => id is not "r1");

    private async Task AssertStoredRouteUntouchedAsync()
    {
        await Assert.That(_server.Routes["r1"].ToJsonString()).IsEqualTo(_stored);
        await Assert.That(_server.Changes).DoesNotContain(c => c.EndsWith("route r1"));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_Same_Leg_Goes_On_And_The_Route_Ends_Where_The_Helm_Chose(bool reverse)
    {
        _server.Follow("r1", 2, reverse);
        using var ona = await Plotter.OnAsync(_server);
        var before = _server.State;

        var ended = await ona.EndAtAsync(4);

        await Assert.That((ended, (string)_server.Routes[CopyId!]["name"]!)).IsEqualTo((new RouteEndResult(true, null), "Route r1 → WP 5"));
        await Assert.That(_server.State).IsEqualTo(before with { Id = CopyId });
        await Assert.That(_server.Reverse).IsFalse();
        await Assert.That(_server.ArrivalCircle).IsEqualTo(77);
        await Assert.That(_server.Routes[CopyId!]["feature"]!["geometry"]!["coordinates"]!.AsArray().Count).IsEqualTo(5);
        await AssertStoredRouteUntouchedAsync();
    }

    [Test]
    public async Task A_Leg_That_Was_Started_Anew_Keeps_Its_Line()
    {
        _server.Follow("r1", 3);
        _server.Restart();
        using var ona = await Plotter.OnAsync(_server);
        var before = _server.State;
        // The boat has sailed on since.
        _server.Boat = (47.08, 8.0);

        await Assert.That((await ona.EndAtAsync(4)).IsEnded).IsTrue();

        await Assert.That(_server.State).IsEqualTo(before with { Id = CopyId });
    }

    /// <summary>Its start has no waypoint to take the place of: the server
    /// starts it at the boat, as it did before.</summary>
    [Test]
    public async Task The_First_Leg_Starts_At_The_Boat_Again()
    {
        _server.Follow("r1", 0);
        using var ona = await Plotter.OnAsync(_server);
        var before = _server.State;
        _server.Boat = (47.04, 8.01);

        await Assert.That((await ona.EndAtAsync(4)).IsEnded).IsTrue();

        await Assert.That(_server.State).IsEqualTo(before with { Id = CopyId, Previous = _server.Boat });
    }

    /// <summary>Started at the boat again, the leg would lead back.</summary>
    [Test]
    [Arguments(0, false)]
    [Arguments(1, true)]
    public async Task A_Boat_Past_The_First_Waypoint_Is_Not_Turned_Back(int next, bool ends)
    {
        _server.Follow("r1", next);
        using var ona = await Plotter.OnAsync(_server);
        ona.Client.Data.ApplyBool(OnaPlotter.Utilities.SkPaths.Navigation.Course.CalcValues.PerpendicularPassed, true);
        var before = _server.State;

        var ended = await ona.EndAtAsync(4);

        await Assert.That(ended).IsEqualTo(ends ? new RouteEndResult(true, null) : RouteEndResult.Refused(RouteEndFlow.PastFirst));
        if (!ends) await Assert.That(_server.State).IsEqualTo(before);
    }

    /// <summary>A server without the plugin that tells it: the boat's position
    /// does, also when it passed the waypoint far to the side.</summary>
    [Test]
    [Arguments(46.97, 8.1, false)]
    [Arguments(47.01, 8.1, true)]
    public async Task A_Boat_Past_The_First_Waypoint_Is_Known_By_Its_Position(double lat, double lon, bool ends)
    {
        _server.Follow("r1", 0);
        using var ona = await Plotter.OnAsync(_server);
        ona.Client.Data.ApplyPosition(lat, lon);

        var ended = await ona.EndAtAsync(4);

        await Assert.That(ended).IsEqualTo(ends ? new RouteEndResult(true, null) : RouteEndResult.Refused(RouteEndFlow.PastFirst));
        await Assert.That(_server.ActiveId).IsEqualTo(ends ? CopyId : "r1");
    }

    /// <summary>The route went on, or back, before the helm's tap reached the
    /// server: what the helm chose is still ahead, and the copy is of the leg the
    /// server is on.</summary>
    [Test]
    [Arguments(2, 4)]
    [Arguments(2, 1)]
    public async Task A_Leg_That_Changed_Unheard_Before_Is_The_One_Copied(int seen, int is_)
    {
        _server.Follow("r1", seen);
        using var ona = await Plotter.OnAsync(_server);
        var shown = ona.Shown();
        _server.Step(is_);
        var before = _server.State;

        await Assert.That((await ona.End.EndAtAsync(shown, 4)).IsEnded).IsTrue();

        await Assert.That(_server.State).IsEqualTo(before with { Id = CopyId });
    }

    // --- The course changes meanwhile ---------------------------------------------------------

    /// <summary>A copy belongs to the leg it was made for. On any other the
    /// start of that leg, where the boat was a while ago, may lie ahead of it:
    /// nothing is sent to the course, whenever in between the leg
    /// changed.</summary>
    [Test]
    [MatrixDataSource]
    public async Task A_Copy_Of_Another_Leg_Is_Never_Followed(
        [Matrix("GET route", "PUT route", "GET course")] string during,
        [Matrix(true, false)] bool startedAnew,
        [Matrix(1, 2, 4)] int to)
    {
        _server.Boat = (47.25, 8.3);
        _server.Follow("r1", 3);
        if (startedAnew) _server.Restart();
        using var ona = await Plotter.OnAsync(_server);
        (string?, int, (double, double)?, (double, double)?) meant = default;
        // Of the two questions the second.
        On(during, () => { _server.Step(to); meant = _server.State; return null; }, time: during == "GET course" ? 2 : 1);

        var ended = await ona.EndAtAsync(5);

        await Assert.That(ended).IsEqualTo(RouteEndResult.Refused(RouteEndFlow.LegChanged));
        await Assert.That(_server.State).IsEqualTo(meant);
        await Assert.That(CopyId).IsNull();
        await Assert.That(_server.Changes).DoesNotContain(c => c.StartsWith("PUT activeRoute"));
    }

    /// <summary>The answer is of the leg before, and the stream has told of the
    /// next one, or of a new start.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_Answer_That_Was_Overtaken_Is_Not_Believed(bool startedAnew)
    {
        _server.Follow("r1", 3);
        using var ona = await Plotter.OnAsync(_server);
        On("GET course", () =>
        {
            var answer = _server.CourseNow();
            _ = startedAnew ? _server.Restart() : _server.Step(4);
            return answer;
        }, time: 2);

        await Assert.That((await ona.EndAtAsync(5)).Error).IsEqualTo(RouteEndFlow.LegChanged);
        await Assert.That(_server.ActiveId).IsEqualTo("r1");
    }

    /// <summary>The server is a leg on, and another plotter puts it back right
    /// after the last question: the stream catches up with the leg it showed
    /// before, and the answer is of the other one.</summary>
    [Test]
    public async Task A_Leg_Put_Back_Is_Not_Followed_From_The_Answers_Leg()
    {
        _server.Follow("r1", 3);
        using var ona = await Plotter.OnAsync(_server);
        var shown = ona.Shown();
        _server.IsStreamBehind = true;
        _server.Step(4);
        On("GET course", () =>
        {
            var answer = _server.CourseNow();
            _server.Step(3);
            _server.IsStreamBehind = false;
            return answer;
        }, time: 2);

        await Assert.That((await ona.End.EndAtAsync(shown, 5)).IsEnded).IsFalse();
        await Assert.That((_server.ActiveId, _server.Index)).IsEqualTo(("r1", 3));
    }

    /// <summary>All see a copy, so none is made for a course that is known to be
    /// over.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task No_Copy_Is_Made_Once_The_Course_Is_Another(bool stopped)
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        On("GET route", () => { if (stopped) _ = ona.Stop.RequestStopAsync(); else _server.Step(3); });

        await Assert.That((await ona.EndAtAsync(4)).IsEnded).IsFalse();
        await Assert.That(_server.Changes).DoesNotContain(c => c.StartsWith("PUT route"));
    }

    /// <summary>The stream catches up with a leg that the server was on
    /// already.</summary>
    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task A_Stream_That_Was_Only_Behind_Is_No_Change(int time)
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        var shown = ona.Shown();
        _server.IsStreamBehind = true;
        _server.Step(3);
        On("GET course", () => { _server.IsStreamBehind = false; return null; }, time);

        await Assert.That((await ona.End.EndAtAsync(shown, 5)).IsEnded).IsTrue();
        await Assert.That((_server.ActiveId, _server.Index)).IsEqualTo((CopyId, 3));
    }

    /// <summary>The copy is there for all to see before it is followed.</summary>
    [Test]
    [Arguments("GET course", true)]
    [Arguments("GET route", false)]
    public async Task A_Copy_Changed_Before_It_Is_Followed_Is_Not_Followed_Nor_Deleted(string during, bool heard)
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        On(during, () =>
        {
            var changed = _server.Routes[CopyId!].DeepClone();
            changed["feature"]!["geometry"]!["coordinates"]![2]![1] = 47.35;
            if (heard) _server.Change(CopyId!, changed);
            else _server.Routes[CopyId!] = changed;
            return null;
        }, time: 2);

        await Assert.That((await ona.EndAtAsync(4)).Error).IsEqualTo(RouteRequests.CopyChanged);
        await Assert.That(_server.ActiveId).IsEqualTo("r1");
        await Assert.That(CopyId).IsNotNull();
    }

    [Test]
    public async Task A_Copy_Another_Plotter_Follows_By_Then_Stays()
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        On("GET course", () => { _server.Follow(CopyId!, 1); return null; }, time: 2);

        await Assert.That((await ona.EndAtAsync(4)).IsEnded).IsFalse();
        await Assert.That((_server.ActiveId, _server.Index)).IsEqualTo((CopyId, 1));
    }

    [Test]
    public async Task A_Copy_Changed_While_The_Answer_Was_Lost_Is_Not_Told_As_The_End()
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        _server.Unanswered.Add("PUT activeRoute");
        On("GET course", () => { _server.Routes[CopyId!]["name"] = "Tonight"; return null; }, time: 3);

        var ended = await ona.EndAtAsync(4);

        await Assert.That((ended.IsEnded, ended.IsUnknown)).IsEqualTo((false, true));
        await Assert.That(CopyId).IsNotNull();
    }

    /// <summary>Without the start the leg would get the line from the waypoint
    /// before. The first leg the server starts at the boat anyway.</summary>
    [Test]
    [Arguments(2, RouteEndFlow.LineUnknown)]
    [Arguments(0, null)]
    public async Task A_Leg_Whose_Start_Is_Not_Told_Is_Not_Copied(int next, string? why)
    {
        var server = new CourseServer { TellsNoStart = true };
        server.Store("r1", 47.0, 47.1, 47.2, 47.3);
        server.Follow("r1", next);
        using var ona = await Plotter.OnAsync(server);

        await Assert.That((await ona.EndAtAsync(2)).Error).IsEqualTo(why);
        await Assert.That(server.ActiveId == "r1").IsEqualTo(why is not null);
    }

    public enum Meanwhile { PastTheEnd, AnotherRoute, TurnedRound, GoTo, Stopped, StartedAnew, Changed, Removed }

    /// <summary>What the helm chose is not there any more: nothing is sent to
    /// the course, and the copy goes.</summary>
    [Test]
    [Arguments(Meanwhile.PastTheEnd, "the boat is past WP 5")]
    [Arguments(Meanwhile.AnotherRoute, RouteLegMoves.CourseChanged)]
    [Arguments(Meanwhile.TurnedRound, RouteLegMoves.CourseChanged)]
    [Arguments(Meanwhile.GoTo, RouteLegMoves.CourseChanged)]
    [Arguments(Meanwhile.Stopped, RouteLegMoves.CourseChanged)]
    [Arguments(Meanwhile.StartedAnew, RouteEndFlow.LegChanged)]
    [Arguments(Meanwhile.Changed, RouteRequests.RouteChanged)]
    [Arguments(Meanwhile.Removed, RouteRequests.RouteChanged)]
    public async Task A_Course_That_Is_Another_One_By_Then_Stays(Meanwhile what, string why)
    {
        _server.Store("r2", 50, 51);
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        var shown = ona.Shown();
        (string?, int, (double, double)?, (double, double)?) meant = default;
        On("PUT route", () =>
        {
            Happen();
            meant = _server.State;
        });

        var ended = await ona.End.EndAtAsync(shown, 4);

        await Assert.That(ended).IsEqualTo(RouteEndResult.Refused(why));
        await Assert.That(_server.State).IsEqualTo(meant);
        await Assert.That(_server.Changes).DoesNotContain(c => c.StartsWith("PUT activeRoute"));
        await Assert.That(_server.Routes.Keys).DoesNotContain(id => id is not ("r1" or "r2"));

        void Happen()
        {
            switch (what)
            {
                case Meanwhile.PastTheEnd: _server.Step(5); break;
                case Meanwhile.AnotherRoute: _server.Follow("r2", 1); break;
                case Meanwhile.TurnedRound: _server.Follow("r1", 2, reverse: true); break;
                case Meanwhile.GoTo: _server.Go((48.0, 8.0)); break;
                case Meanwhile.Stopped: _server.Go(null); break;
                case Meanwhile.StartedAnew: _server.Restart(); break;
                case Meanwhile.Removed: _server.Change("r1", null); break;
                case Meanwhile.Changed:
                    // A later waypoint: the leg is the same.
                    var route = JsonNode.Parse(_stored)!;
                    route["feature"]!["geometry"]!["coordinates"]![4]![1] = 47.25;
                    _server.Change("r1", route);
                    break;
            }
        }
    }

    /// <summary>The answer is the route as it was, and overtaken by the
    /// change.</summary>
    [Test]
    public async Task A_Route_Changed_While_It_Is_Read_Is_Not_Copied()
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        var changed = JsonNode.Parse(_stored)!;
        changed["feature"]!["geometry"]!["coordinates"]![3]![1] = 47.35;
        On("GET route", () =>
        {
            _server.Change("r1", changed);
            return new(HttpStatusCode.OK) { Content = new StringContent(_stored) };
        });

        await Assert.That((await ona.EndAtAsync(4)).Error).IsEqualTo(RouteRequests.RouteChanged);
        await Assert.That(_server.ActiveId).IsEqualTo("r1");
        await Assert.That(CopyId).IsNull();
    }

    [Test]
    public async Task A_Route_That_Was_Changed_Unheard_Is_Not_Copied()
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        var shown = ona.Shown();
        _server.Routes["r1"]["feature"]!["geometry"]!["coordinates"]![5]![1] = 47.12;

        await Assert.That((await ona.End.EndAtAsync(shown, 4)).Error).IsEqualTo(RouteRequests.RouteChanged);
        _server.Routes.Remove("r1");
        await Assert.That((await ona.End.EndAtAsync(shown, 4)).Error).IsEqualTo("the route is not on the server any more");
        await Assert.That(_server.Changes).IsEmpty();
    }

    // --- A request fails ----------------------------------------------------------------------

    /// <summary>Refused, or never arrived: the route is followed as it
    /// was.</summary>
    [Test]
    [Arguments("GET course", 1, HttpStatusCode.InternalServerError, "HTTP 500")]
    [Arguments("GET course", 1, null, "no link")]
    [Arguments("GET route", 1, null, "no link")]
    [Arguments("PUT route", 1, HttpStatusCode.Unauthorized, CourseApi.WriteAccessError)]
    [Arguments("PUT route", 1, HttpStatusCode.Forbidden, CourseApi.WriteAccessError)]
    [Arguments("PUT route", 1, null, "no answer from the server")]
    [Arguments("GET course", 2, null, "no link")]
    [Arguments("PUT activeRoute", 1, HttpStatusCode.Forbidden, CourseApi.WriteAccessError)]
    [Arguments("PUT activeRoute", 1, HttpStatusCode.BadRequest, "HTTP 400")]
    [Arguments("PUT route", 1, HttpStatusCode.BadRequest, "HTTP 400")]
    [Arguments("GET route", 2, HttpStatusCode.InternalServerError, "HTTP 500")]
    public async Task A_Step_That_Fails_Leaves_The_Course_As_It_Was(string step, int time, HttpStatusCode? answer, string why)
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        var before = _server.State;
        On(step, () => answer is { } status ? new(status) : throw new HttpRequestException("no link"), time);

        var ended = await ona.EndAtAsync(4);

        await Assert.That(ended).IsEqualTo(RouteEndResult.Refused(why));
        await Assert.That(_server.State).IsEqualTo(before);
        await Assert.That(CopyId).IsNull();
        await AssertStoredRouteUntouchedAsync();
    }

    /// <summary>The server took the copy, but its answer was lost: it is there
    /// for the sweeper, and nobody follows it.</summary>
    [Test]
    public async Task A_Copy_Whose_Answer_Was_Lost_Is_Not_Followed()
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        _server.Unanswered.Add("PUT route");

        await Assert.That((await ona.EndAtAsync(4)).Error).IsEqualTo("no answer from the server");
        await Assert.That(_server.ActiveId).IsEqualTo("r1");
    }

    [Test]
    public async Task A_Course_Whose_Answer_Was_Lost_Counts_When_The_Server_Is_On_It()
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        _server.Unanswered.Add("PUT activeRoute");

        await Assert.That((await ona.EndAtAsync(4)).IsEnded).IsTrue();
        await Assert.That(_server.ActiveId).IsEqualTo(CopyId);
    }

    /// <summary>The request may still arrive, so the copy has to be
    /// there.</summary>
    [Test]
    public async Task A_Course_Without_Any_Answer_Is_Told_As_Unknown_And_The_Copy_Stays()
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        var before = _server.State;
        On("PUT activeRoute", () => throw new HttpRequestException("no link"));

        var ended = await ona.EndAtAsync(4);

        await Assert.That((ended.IsEnded, ended.IsUnknown)).IsEqualTo((false, true));
        await Assert.That(_server.State).IsEqualTo(before);
        await Assert.That(CopyId).IsNotNull();
    }

    [Test]
    [Arguments(HttpStatusCode.BadRequest, "server rejected", false)]
    [Arguments(HttpStatusCode.GatewayTimeout, "no answer from the server", true)]
    public async Task A_Refusal_Without_A_Reason_Is_Still_Told(HttpStatusCode answer, string why, bool isUnknown)
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        On("PUT activeRoute", () => new HttpResponseMessage(answer) { Content = new StringContent("""{"error":""}""") });

        var ended = await ona.EndAtAsync(4);

        await Assert.That(ended).IsEqualTo(new RouteEndResult(false, why, isUnknown));
    }

    [Test]
    [Arguments("""{"activeRoute":{"href":"/resources/routes/r1"}}""", RouteLegMoves.LegUnknown)]
    [Arguments("""{"activeRoute":{"href":"/resources/routes/r1","pointIndex":-1}}""", RouteRequests.RouteChanged)]
    public async Task A_Leg_The_Server_Does_Not_Tell_Properly_Is_Not_Copied(string course, string why)
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        On("GET course", () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(course) });

        await Assert.That((await ona.EndAtAsync(4)).Error).IsEqualTo(why);
        await Assert.That(CopyId).IsNull();
    }

    /// <summary>The first leg needs no start, and its waypoint's place is not
    /// held against the route's when the server does not tell it.</summary>
    [Test]
    public async Task A_Server_That_Tells_Only_The_Number_Of_The_First_Waypoint_Is_Enough()
    {
        _server.Follow("r1", 0);
        using var ona = await Plotter.OnAsync(_server);
        _server.Before = name => name == "GET course"
            ? new(HttpStatusCode.OK) { Content = new StringContent("""{"activeRoute":{"href":"/resources/routes/r1","pointIndex":0}}""") }
            : null;

        await Assert.That((await ona.EndAtAsync(4)).IsEnded).IsTrue();
        await Assert.That(_server.ActiveId).IsEqualTo(CopyId);
    }

    // --- Stop and its Undo --------------------------------------------------------------------

    [Test]
    public async Task No_Copy_Is_Made_While_A_Stop_Is_Out()
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        var answered = new TaskCompletionSource();
        _server.Hold = name => name == "DELETE course" ? answered.Task : Task.CompletedTask;
        var stopping = ona.Stop.RequestStopAsync();

        var ended = await ona.EndAtAsync(4);
        answered.SetResult();
        await stopping;

        await Assert.That(ended.Error).IsEqualTo("navigation is being stopped");
        await Assert.That(_server.Changes).DoesNotContain(c => c.StartsWith("PUT route"));
    }

    [Test]
    public async Task A_Stop_Tapped_While_The_Copy_Is_Made_Is_Not_Undone_By_It()
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        // The clear has left the plotter and is still on its way.
        On("DELETE course", () => new(HttpStatusCode.GatewayTimeout));
        Task<StopNavigationResult>? stopping = null;
        var answered = new TaskCompletionSource();
        _server.Hold = name => name == "DELETE course" ? answered.Task : Task.CompletedTask;
        On("PUT route", () => stopping = ona.Stop.RequestStopAsync());

        var ended = await ona.EndAtAsync(4);
        answered.SetResult();
        await stopping!;

        await Assert.That(ended.Error).IsEqualTo("navigation is being stopped");
        await Assert.That(_server.Changes).DoesNotContain(c => c.StartsWith("PUT activeRoute"));
        await Assert.That(CopyId).IsNull();
    }

    [Test]
    public async Task Stop_And_Undo_Bring_The_Route_That_Ends_Early_Back_On_Its_Leg()
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        await ona.EndAtAsync(4);
        _server.Step(3);
        var before = _server.State;

        await ona.Stop.RequestStopAsync();
        await Assert.That(_server.ActiveId).IsNull();
        await Assert.That((await ona.Stop.UndoAsync()).Course.Success).IsTrue();

        await Assert.That(_server.State).IsEqualTo(before);
        await Assert.That(ona.Warnings).IsEmpty();
    }

    // --- Which waypoints ------------------------------------------------------------------------

    [Test]
    [Arguments(0, "1,2,3,4,5")]
    [Arguments(3, "3,4,5")]
    [Arguments(6, "")]
    public async Task It_May_End_At_Any_Waypoint_Ahead_But_The_Last(int next, string ends)
    {
        _server.Follow("r1", next);
        using var ona = await Plotter.OnAsync(_server);
        var shown = ona.Shown();

        await Assert.That(string.Join(',', Enumerable.Range(0, 7).Where(shown.CanEndAt))).IsEqualTo(ends);
        await Assert.That((await ona.EndAtAsync(6)).Error).IsEqualTo("the route cannot end there");
        await Assert.That(_server.Changes).IsEmpty();
    }

    [Test]
    public async Task It_Can_End_Earlier_Still()
    {
        _server.Follow("r1", 0);
        using var ona = await Plotter.OnAsync(_server);
        await ona.EndAtAsync(4);
        string first = CopyId!;
        var before = _server.State;

        await Assert.That((await ona.EndAtAsync(2)).IsEnded).IsTrue();

        await Assert.That((string)_server.Routes[_server.ActiveId!]["name"]!).IsEqualTo("Route r1 → WP 3");
        await Assert.That(_server.ActiveId).IsNotEqualTo(first);
        await Assert.That(_server.State).IsEqualTo(before with { Id = _server.ActiveId });
    }

    [Test]
    public async Task A_Second_Tap_Makes_No_Second_Copy()
    {
        _server.Follow("r1", 2);
        using var ona = await Plotter.OnAsync(_server);
        RouteEndResult second = default;
        On("PUT route", () => second = ona.EndAtAsync(3).Result);

        var first = await ona.EndAtAsync(4);

        await Assert.That(first.IsEnded).IsTrue();
        await Assert.That(second.Error).IsEqualTo("the route is being shortened already");
        await Assert.That(CopyId).IsNotNull();
    }

    private void On(string step, Action act) => On(step, () => { act(); return null; });

    /// <summary>Runs <paramref name="act"/> when the server gets the request
    /// that starts with <paramref name="step"/> for the
    /// <paramref name="time"/>th time.</summary>
    private void On(string step, Func<HttpResponseMessage?> act, int time = 1)
    {
        var before = _server.Before;
        int seen = 0;
        _server.Before = name => before?.Invoke(name)
            ?? (name.StartsWith(step, StringComparison.Ordinal) && ++seen == time ? act() : null);
    }
}
