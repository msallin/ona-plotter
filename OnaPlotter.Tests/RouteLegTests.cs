using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>Pins <see cref="RouteLegMoves.MoveLegAsync"/>: a move of the
/// helm's reaches the server only from the leg the helm saw.</summary>
public class RouteLegTests
{
    private static readonly RouteLeg Seen = new("a", Reverse: true, Index: 2);

    private static FakeCourseApi Server(ApiResult<ActiveRoutePoint?> at, (double, double)? next = null) => new()
    {
        Course = at.Success
            ? FakeCourseApi.Answering(at.Value, next)
            : () => Task.FromResult(ApiResult<ServerCourse>.Fail(at.Error, at.StatusCode)),
        Command = call => call.StartsWith("pointIndex=") ? Task.FromResult(ApiResult.Fail("rejected")) : null,
    };

    private static FakeCourseApi On(string route, int? index, bool reverse) =>
        Server(ApiResult<ActiveRoutePoint?>.Ok(new("/resources/routes/" + route, index, reverse)));

    private static Task<ApiResult> Move(FakeCourseApi server, SeenLeg seen, int to, FakeSignalkClient? client = null) =>
        new CourseQueue(server, client ?? new()).RunAsync(watch => watch.MoveLegAsync(seen, to));

    [Test]
    [Arguments(2, 2)]
    [Arguments(null, 2)]
    [Arguments(null, null)]
    public async Task OnTheLegSeen_SendsTheIndex_AndReturnsTheServersAnswer(int? seenIndex, int? serverIndex)
    {
        var server = On("a", serverIndex, reverse: true);

        var r = await Move(server, new(Seen with { Index = seenIndex }, null), to: 4);

        await Assert.That(server.Calls).IsEquivalentTo(["pointIndex=4"]);
        await Assert.That(r.Error).IsEqualTo("rejected");
    }

    [Test]
    public async Task AlreadyThere_SendsNothing_AndSucceeds()
    {
        var server = On("a", 4, reverse: true);

        await Assert.That((await Move(server, new(Seen, null), to: 4)).Success).IsTrue();
        await Assert.That(server.Calls).IsEmpty();
    }

    [Test]
    [Arguments("b", 2, true)]
    [Arguments("a", 2, false)]
    [Arguments("a", 3, true)]
    [Arguments("a", 4, false)]
    public async Task OnAnotherLeg_SendsNothing_AndSaysSo(string route, int index, bool reverse)
    {
        var server = On(route, index, reverse);

        var r = await Move(server, new(Seen, null), to: 4);

        await Assert.That((r.Error, r.IsOutcomeUnknown)).IsEqualTo((RouteLegMoves.CourseChanged, false));
        await Assert.That(server.Calls).IsEmpty();
    }

    /// <summary>Another plotter puts a waypoint in: the next one has the same
    /// number, and is another place.</summary>
    [Test]
    [Arguments(47.1, false)]
    [Arguments(47.2, true)]
    public async Task OnTheLegSeen_ToAnotherWaypoint_SendsNothing_AndSaysSo(double serverNext, bool sent)
    {
        var server = Server(ApiResult<ActiveRoutePoint?>.Ok(new("/resources/routes/a", 2, true)), (serverNext, 8));

        var r = await Move(server, new(Seen, (47.2, 8)), to: 3);

        await Assert.That(r.Error).IsEqualTo(sent ? "rejected" : RouteLegMoves.CourseChanged);
        await Assert.That(r.IsOutcomeUnknown).IsEqualTo(sent);
        await Assert.That(server.Calls.Count).IsEqualTo(sent ? 1 : 0);
    }

    [Test]
    public async Task ALegTheServerDoesNotTell_SendsNothing_AndSaysSo()
    {
        var server = On("a", null, reverse: true);

        var r = await Move(server, new(Seen, null), to: 4);

        await Assert.That(r.Error).IsEqualTo(RouteLegMoves.LegUnknown);
        await Assert.That(r.IsOutcomeUnknown).IsFalse();
        await Assert.That(server.Calls).IsEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task WithoutARouteOrAnAnswer_SendsNothing(bool answered)
    {
        var server = Server(answered
            ? ApiResult<ActiveRoutePoint?>.Ok(null)
            : ApiResult<ActiveRoutePoint?>.Fail("timeout", 504));

        var r = await Move(server, new(Seen, null), to: 4);

        await Assert.That((r.Error, r.IsOutcomeUnknown)).IsEqualTo((answered ? RouteLegMoves.CourseChanged : "timeout", false));
        await Assert.That(server.Calls).IsEmpty();
    }

    [Test]
    [Arguments("a", 8.0, true)]
    [Arguments("b", 8.0, false)]
    [Arguments("a", 9.0, false)]
    [Arguments("a", null, false)]
    public async Task ALegIsTheSameOne_OnlyOnTheSameRouteToTheSameWaypoint(string route, double? longitude, bool same)
    {
        var seen = new SeenLeg(Seen, (47, 8));
        var other = new SeenLeg(Seen with { RouteId = route }, longitude is { } lon ? (47, lon) : null);

        await Assert.That(seen.IsSameAs(other)).IsEqualTo(same);
    }

    [Test]
    public async Task AGoToTheServerTells_IsTheOneTheStreamHolds()
    {
        var data = new NavigationData(TestClock.New());
        data.ApplyCourseNextPointPosition(47, 8);

        var told = SeenLeg.Of(new ServerCourse(null, ServerAutoAdvance.Absent, (47, 8)));

        await Assert.That(told.IsSameAs(SeenLeg.Of(data))).IsTrue();
    }

    /// <summary>The course the stream holds changes while the server is
    /// asked.</summary>
    private static (FakeCourseApi Server, FakeSignalkClient Client) Overtaken(int serverIndex, Action<NavigationData> meanwhile)
    {
        var client = new FakeSignalkClient();
        var answer = FakeCourseApi.Answering(new("/resources/routes/a", serverIndex, true), (47.2, 8));
        var server = On("a", serverIndex, reverse: true);
        server.Course = () =>
        {
            meanwhile(client.Data);
            return answer();
        };
        return (server, client);
    }

    private static void Tell(NavigationData data, string route, int index, double latitude)
    {
        data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/" + route);
        data.ApplyBool("navigation.course.activeRoute.reverse", true);
        data.Apply("navigation.course.activeRoute.pointIndex", index);
        data.ApplyCourseNextPointPosition(latitude, 8);
    }

    [Test]
    [Arguments("a", true)]
    [Arguments("b", false)]
    public async Task AlreadyThere_ButTheCourseHasLeftSinceTheQuestion_IsNoSuccess(string route, bool success)
    {
        var (server, client) = Overtaken(4, data => Tell(data, route, 4, 47.2));

        var r = await Move(server, new(Seen, null), to: 4, client);

        await Assert.That((r.Success, r.Error)).IsEqualTo((success, success ? null : RouteLegMoves.CourseChanged));
        await Assert.That(server.Calls).IsEmpty();
    }

    /// <summary>Without a number the waypoint tells nothing of the leg.</summary>
    [Test]
    [Arguments(2, false)]
    [Arguments(null, true)]
    public async Task AnotherWaypointToldMeanwhile_StopsOnlyAMoveFromAKnownLeg(int? seenIndex, bool sent)
    {
        var client = new FakeSignalkClient();
        var server = On("a", 2, reverse: true);
        server.Course = () =>
        {
            Tell(client.Data, "a", 2, 47.3);
            return FakeCourseApi.Answering(new("/resources/routes/a", 2, true), seenIndex is null ? null : (47.2, 8))();
        };

        var r = await Move(server, new(Seen with { Index = seenIndex }, (47.2, 8)), to: 4, client);

        await Assert.That(server.Calls.Count).IsEqualTo(sent ? 1 : 0);
        await Assert.That(r.Error).IsEqualTo(sent ? "rejected" : RouteLegMoves.CourseChanged);
    }

    /// <summary>Also when the move is refused.</summary>
    [Test]
    public async Task TheAnswer_TellsWhetherTheServerMovesRoutesOn()
    {
        var client = new FakeSignalkClient();
        var data = client.Data;
        await Move(On("b", 2, reverse: true), new(Seen, null), to: 4, client);
        await Assert.That(data.ServerAutoAdvance).IsEqualTo(ServerAutoAdvance.Absent);

        // No answer: what is held stays, from an earlier connection as well.
        data.ApplyString("navigation.course.autoAdvance", "either");
        data.EndConnection();
        var noAnswer = Server(ApiResult<ActiveRoutePoint?>.Fail("timeout", 504));
        await Move(noAnswer, new(Seen, null), to: 4, client);
        await Assert.That(data.ServerAutoAdvance?.Mode).IsEqualTo(RouteAdvanceMode.Either);
    }
}
