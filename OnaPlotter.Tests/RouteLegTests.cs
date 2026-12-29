using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>Pins <see cref="RouteLegMoves.MoveLegAsync"/>: a move of the
/// helm's reaches the server only from the leg the helm saw.</summary>
public class RouteLegTests
{
    private static readonly RouteLeg Seen = new("a", Reverse: true, Index: 2);

    private sealed class Server(ApiResult<ActiveRoutePoint?> at, (double, double)? next = null) : ICourseApi
    {
        public List<int> Sent { get; } = [];
        public Task<ApiResult> SetAutoAdvanceAsync(RouteAdvanceMode mode, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult<ServerCourse>> GetCourseAsync(CancellationToken ct = default) => Task.FromResult(at.Success
            ? ApiResult<ServerCourse>.Ok(new(at.Value, ServerAutoAdvance.Absent, next))
            : ApiResult<ServerCourse>.Fail(at.Error, at.StatusCode));
        public Task<ApiResult> ReplaceActiveRouteAsync(string routeId, int pointIndex, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> RestartAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetPointIndexAsync(int pointIndex, CancellationToken ct = default)
        {
            Sent.Add(pointIndex);
            return Task.FromResult(ApiResult.Fail("rejected"));
        }
        public Task<ApiResult> SetDestinationAsync(string waypointId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetDestinationPositionAsync(double latitude, double longitude, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetActiveRouteAsync(string routeId, int pointIndex = 0, bool reverse = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> ClearAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static Server On(string route, int? index, bool reverse) =>
        new(ApiResult<ActiveRoutePoint?>.Ok(new("/resources/routes/" + route, index, reverse)));

    private static Task<ApiResult> Move(Server server, SeenLeg seen, int to, FakeSignalkClient? client = null) =>
        new CourseQueue(server, client ?? new()).RunAsync(watch => watch.MoveLegAsync(seen, to));

    [Test]
    [Arguments(2, 2)]
    [Arguments(null, 2)]
    [Arguments(null, null)]
    public async Task OnTheLegSeen_SendsTheIndex_AndReturnsTheServersAnswer(int? seenIndex, int? serverIndex)
    {
        var server = On("a", serverIndex, reverse: true);

        var r = await Move(server, new(Seen with { Index = seenIndex }, null), to: 4);

        await Assert.That(server.Sent).IsEquivalentTo([4]);
        await Assert.That(r.Error).IsEqualTo("rejected");
    }

    [Test]
    public async Task AlreadyThere_SendsNothing_AndSucceeds()
    {
        var server = On("a", 4, reverse: true);

        await Assert.That((await Move(server, new(Seen, null), to: 4)).Success).IsTrue();
        await Assert.That(server.Sent).IsEmpty();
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
        await Assert.That(server.Sent).IsEmpty();
    }

    /// <summary>Another plotter puts a waypoint in: the next one has the same
    /// number, and is another place.</summary>
    [Test]
    [Arguments(47.1, false)]
    [Arguments(47.2, true)]
    public async Task OnTheLegSeen_ToAnotherWaypoint_SendsNothing_AndSaysSo(double serverNext, bool sent)
    {
        var server = new Server(ApiResult<ActiveRoutePoint?>.Ok(new("/resources/routes/a", 2, true)), (serverNext, 8));

        var r = await Move(server, new(Seen, (47.2, 8)), to: 3);

        await Assert.That(r.Error).IsEqualTo(sent ? "rejected" : RouteLegMoves.CourseChanged);
        await Assert.That(r.IsOutcomeUnknown).IsEqualTo(sent);
        await Assert.That(server.Sent.Count).IsEqualTo(sent ? 1 : 0);
    }

    [Test]
    public async Task ALegTheServerDoesNotTell_SendsNothing_AndSaysSo()
    {
        var server = On("a", null, reverse: true);

        var r = await Move(server, new(Seen, null), to: 4);

        await Assert.That(r.Error).IsEqualTo(RouteLegMoves.LegUnknown);
        await Assert.That(r.IsOutcomeUnknown).IsFalse();
        await Assert.That(server.Sent).IsEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task WithoutARouteOrAnAnswer_SendsNothing(bool answered)
    {
        var server = new Server(answered
            ? ApiResult<ActiveRoutePoint?>.Ok(null)
            : ApiResult<ActiveRoutePoint?>.Fail("timeout", 504));

        var r = await Move(server, new(Seen, null), to: 4);

        await Assert.That((r.Error, r.IsOutcomeUnknown)).IsEqualTo((answered ? RouteLegMoves.CourseChanged : "timeout", false));
        await Assert.That(server.Sent).IsEmpty();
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
        var noAnswer = new Server(ApiResult<ActiveRoutePoint?>.Fail("timeout", 504));
        await Move(noAnswer, new(Seen, null), to: 4, client);
        await Assert.That(data.ServerAutoAdvance?.Mode).IsEqualTo(RouteAdvanceMode.Either);
    }
}
