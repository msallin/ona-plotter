using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins <see cref="CourseStopDim"/>: the chart's route and course line
/// follow <see cref="StopNavigationFlow.CourseStopPending"/>, including a
/// stop started on another page before the chart opened.
/// </summary>
public class CourseStopDimTests
{
    private sealed class RecordingRouteJs : IMapRouteJs
    {
        public List<bool> Stopping { get; } = [];
        public Task SetActiveRouteStoppingAsync(bool stopping) { Stopping.Add(stopping); return Task.CompletedTask; }
        public Task AddRouteAsync(string id, string? name, double[][] coords, double totalNm, string?[]? pointLabels = null) => Task.CompletedTask;
        public Task UpdateRouteAsync(string id, string? name, double[][] coords, double totalNm, string?[]? pointLabels = null) => Task.CompletedTask;
        public Task RemoveRouteAsync(string id) => Task.CompletedTask;
        public Task SetActiveRouteAsync(double[][] coords, int wpIndex, string routeId, string routeName, double totalNm, bool stopping) => Task.CompletedTask;
        public Task ClearActiveRouteAsync() => Task.CompletedTask;
        public Task SetActiveRouteWaypointLabelsAsync(RouteWaypointLabel?[] labels) => Task.CompletedTask;
        public Task SetActiveOverlayHiddenAsync(bool hidden) => Task.CompletedTask;
        public Task ClearCourseLineAsync() => Task.CompletedTask;
    }

    private sealed class ClearingCourseApi : ICourseApi
    {
        public Task<ApiResult> ClearAsync(CancellationToken ct = default) => Task.FromResult(ApiResult.Ok);
        public Task<ApiResult> SetDestinationAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ApiResult> SetDestinationPositionAsync(double lat, double lon, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ApiResult> SetActiveRouteAsync(string routeId, int p = 0, bool r = false, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ApiResult> AdvanceActiveRouteAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ApiResult> SetPointIndexAsync(int p, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private static (StopNavigationFlow flow, FakeSignalkClient client, FakeTimeProvider time) NewFlow()
    {
        var client = new FakeSignalkClient();
        client.Connect();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var flow = new StopNavigationFlow(new ClearingCourseApi(), client, _ => { }, time);
        return (flow, client, time);
    }

    [Test]
    public async Task Stop_Started_On_Resources_Is_Pending_And_Dimmed_When_The_Map_Opens()
    {
        // The helm taps Stop on the Resources page (the app's one flow,
        // the call that page makes), the server has not cleared yet, and
        // they open the chart: the stop is still pending there and the
        // chart dims as soon as its route JS is up.
        var (flow, client, time) = NewFlow();
        client.Data.ApplyString(SkPaths.Navigation.Course.ActiveRouteHref, "/resources/routes/r1");
        client.Data.ApplyCourseNextPointPosition(54.6, 11.3);
        await flow.RequestStopAsync();
        time.Advance(TimeSpan.FromSeconds(2));
        client.RaiseDataChanged();

        var js = new RecordingRouteJs();
        var dim = new CourseStopDim(flow, js);
        await dim.SyncAsync();

        await Assert.That(flow.CourseStopPending).IsTrue();
        await Assert.That(js.Stopping).IsEquivalentTo(new[] { true }, CollectionOrdering.Matching);

        // The server confirms: the chart's dim lifts.
        client.Data.ClearCourse();
        client.RaiseDataChanged();
        time.Advance(StopNavigationFlow.ClearSettle);
        client.RaiseDataChanged();
        await dim.SyncAsync();

        await Assert.That(js.Stopping).IsEquivalentTo(new[] { true, false }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Stop_That_Ended_Unseen_Does_Not_Leave_The_Next_One_Undimmed()
    {
        // The chart opens mid-stop and dims; that stop ends before the
        // page heard of it, and a new one starts: the chart must dim for
        // the new stop although it still holds "dimmed" from the old one.
        var (flow, client, _) = NewFlow();
        client.Data.ApplyCourseNextPointPosition(54.6, 11.3);
        await flow.RequestStopAsync();
        var js = new RecordingRouteJs();
        var dim = new CourseStopDim(flow, js);
        await dim.SyncAsync();

        await flow.SupersedeWithAsync(() => Task.FromResult(ApiResult.Ok));
        await flow.RequestStopAsync();
        await dim.SyncAsync();

        await Assert.That(flow.CourseStopPending).IsTrue();
        await Assert.That(js.Stopping).IsEquivalentTo(new[] { true, true }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Route_Dims_While_The_Clear_Request_Is_Out()
    {
        // Slow link: the tap shows at once, not when the server answers.
        var client = new FakeSignalkClient();
        client.Connect();
        client.Data.ApplyCourseNextPointPosition(54.6, 11.3);
        var api = new GatedCourseApi();
        var flow = new StopNavigationFlow(api, client, _ => { }, new FakeTimeProvider());
        var js = new RecordingRouteJs();
        var dim = new CourseStopDim(flow, js);

        var request = flow.RequestStopAsync();
        await dim.SyncAsync();
        await Assert.That(js.Stopping).IsEquivalentTo(new[] { true }, CollectionOrdering.Matching);

        api.Answer.SetResult(ApiResult.Fail("refused"));
        await request;
        await dim.SyncAsync();
        await Assert.That(js.Stopping).IsEquivalentTo(new[] { true, false }, CollectionOrdering.Matching);
    }

    private sealed class GatedCourseApi : ICourseApi
    {
        public TaskCompletionSource<ApiResult> Answer { get; } = new();
        public Task<ApiResult> ClearAsync(CancellationToken ct = default) => Answer.Task;
        public Task<ApiResult> SetDestinationAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ApiResult> SetDestinationPositionAsync(double lat, double lon, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ApiResult> SetActiveRouteAsync(string routeId, int p = 0, bool r = false, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ApiResult> AdvanceActiveRouteAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ApiResult> SetPointIndexAsync(int p, CancellationToken ct = default) => throw new NotImplementedException();
    }

    [Test]
    public async Task Chart_Opened_Without_A_Stop_Pushes_Nothing()
    {
        var (flow, _, _) = NewFlow();
        var js = new RecordingRouteJs();

        await new CourseStopDim(flow, js).SyncAsync();

        await Assert.That(js.Stopping).IsEmpty();
    }

    [Test]
    public async Task Repeated_Syncs_Push_Only_A_Change()
    {
        var (flow, client, _) = NewFlow();
        client.Data.ApplyCourseNextPointPosition(54.6, 11.3);
        var js = new RecordingRouteJs();
        var dim = new CourseStopDim(flow, js);

        await flow.RequestStopAsync();
        await dim.SyncAsync();
        await dim.SyncAsync();
        await flow.SupersedeWithAsync(() => Task.FromResult(ApiResult.Ok));
        await dim.SyncAsync();
        await dim.SyncAsync();

        await Assert.That(js.Stopping).IsEquivalentTo(new[] { true, false }, CollectionOrdering.Matching);
    }
}
