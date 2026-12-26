using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>Pins <see cref="RouteLegMoves.MoveLegAsync"/>: a move of the
/// helm's reaches the server only from the leg the helm saw.</summary>
public class RouteLegTests
{
    private static readonly RouteLeg Seen = new("a", Reverse: true, Index: 2);

    private sealed class Server(ApiResult<ActiveRoutePoint?> at) : ICourseApi
    {
        public List<int> Sent { get; } = [];
        public Task<ApiResult> SetAutoAdvanceAsync(RouteAdvanceMode mode, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult<ServerCourse>> GetCourseAsync(CancellationToken ct = default) => Task.FromResult(at.Success
            ? ApiResult<ServerCourse>.Ok(new(at.Value, ServerAutoAdvance.Absent))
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

    [Test]
    [Arguments(2, 2)]
    [Arguments(null, 2)]
    [Arguments(null, null)]
    public async Task OnTheLegSeen_SendsTheIndex_AndReturnsTheServersAnswer(int? seenIndex, int? serverIndex)
    {
        var server = On("a", serverIndex, reverse: true);

        var r = await server.MoveLegAsync(new NavigationData(), Seen with { Index = seenIndex }, to: 4);

        await Assert.That(server.Sent).IsEquivalentTo([4]);
        await Assert.That(r.Error).IsEqualTo("rejected");
    }

    [Test]
    public async Task AlreadyThere_SendsNothing_AndSucceeds()
    {
        var server = On("a", 4, reverse: true);

        await Assert.That((await server.MoveLegAsync(new NavigationData(), Seen, to: 4)).Success).IsTrue();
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

        var r = await server.MoveLegAsync(new NavigationData(), Seen, to: 4);

        await Assert.That(r.Error).IsEqualTo(RouteLegMoves.CourseChanged);
        await Assert.That(server.Sent).IsEmpty();
    }

    [Test]
    public async Task ALegTheServerDoesNotTell_SendsNothing_AndSaysSo()
    {
        var server = On("a", null, reverse: true);

        var r = await server.MoveLegAsync(new NavigationData(), Seen, to: 4);

        await Assert.That(r.Error).IsEqualTo(RouteLegMoves.LegUnknown);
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

        var r = await server.MoveLegAsync(new NavigationData(), Seen, to: 4);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.StatusCode).IsEqualTo(answered ? null : 504);
        await Assert.That(server.Sent).IsEmpty();
    }

    /// <summary>Also when the move is refused.</summary>
    [Test]
    public async Task TheAnswer_TellsWhetherTheServerMovesRoutesOn()
    {
        var data = new NavigationData();
        await On("b", 2, reverse: true).MoveLegAsync(data, Seen, to: 4);
        await Assert.That(data.ServerAutoAdvance).IsEqualTo(ServerAutoAdvance.Absent);

        // No answer: what is held stays, from an earlier connection as well.
        data.ApplyString("navigation.course.autoAdvance", "either");
        data.EndConnection();
        var noAnswer = new Server(ApiResult<ActiveRoutePoint?>.Fail("timeout", 504));
        await noAnswer.MoveLegAsync(data, Seen, to: 4);
        await Assert.That(data.ServerAutoAdvance?.Mode).IsEqualTo(RouteAdvanceMode.Either);
    }
}
