using OnaPlotter.Tests.Services.Resources;
using OnaPlotter.Tests.Services.Routes;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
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
    private static (CourseStopDim Dim, ChartCallRecorder Chart) NewDim(StopNavigationFlow flow)
    {
        var chart = new ChartCallRecorder();
        return (new CourseStopDim(flow, new FakeMapLayers(chart.Around(MapLayers.Silent))), chart);
    }

    private static bool[] Stopping(ChartCallRecorder chart) => [.. chart.Calls.Select(c => (bool)c.Arguments[0]!)];

    private sealed class ClearingCourseApi : ICourseApi
    {
        public Task<ApiResult> SetAutoAdvanceAsync(RouteAdvanceMode mode, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult<ServerCourse>> GetCourseAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> ClearAsync(CancellationToken ct = default) => Task.FromResult(ApiResult.Ok);
        public Task<ApiResult> SetDestinationAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ApiResult> SetDestinationPositionAsync(double lat, double lon, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ApiResult> SetActiveRouteAsync(string routeId, int p = 0, bool r = false, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ApiResult> ReplaceActiveRouteAsync(string routeId, int pointIndex, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> RestartAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetPointIndexAsync(int p, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private static (StopNavigationFlow flow, FakeSignalkClient client, FakeTimeProvider time) NewFlow()
    {
        var client = new FakeSignalkClient();
        client.Connect();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var flow = Plotter.StopOf(new ClearingCourseApi(), client, _ => { }, time);
        return (flow, client, time);
    }

    [Test]
    public async Task Stop_Started_On_Resources_Is_Pending_And_Dimmed_When_The_Map_Opens()
    {
        // The helm taps Stop on the Resources page (the app's one flow,
        // the call that page makes), the server has not cleared yet, and
        // they open the chart: the stop is still pending there and the
        // chart dims as soon as its map is up.
        var (flow, client, time) = NewFlow();
        client.Data.ApplyString(SkPaths.Navigation.Course.ActiveRouteHref, "/resources/routes/r1");
        client.Data.ApplyCourseNextPointPosition(54.6, 11.3);
        await flow.RequestStopAsync();
        time.Advance(TimeSpan.FromSeconds(2));
        client.RaiseDataChanged();

        var (dim, chart) = NewDim(flow);
        dim.Sync();

        await Assert.That(flow.CourseStopPending).IsTrue();
        await Assert.That(Stopping(chart)).IsEquivalentTo(new[] { true }, CollectionOrdering.Matching);

        // The server confirms: the chart's dim lifts.
        client.Data.ClearCourse();
        client.RaiseDataChanged();
        time.Advance(StopNavigationFlow.ClearSettle);
        client.RaiseDataChanged();
        dim.Sync();

        await Assert.That(Stopping(chart)).IsEquivalentTo(new[] { true, false }, CollectionOrdering.Matching);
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
        var (dim, chart) = NewDim(flow);
        dim.Sync();

        await flow.SupersedeWithAsync(() => Task.FromResult(ApiResult.Ok));
        await flow.RequestStopAsync();
        dim.Sync();

        await Assert.That(flow.CourseStopPending).IsTrue();
        await Assert.That(Stopping(chart)).IsEquivalentTo(new[] { true, true }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Route_Dims_While_The_Clear_Request_Is_Out()
    {
        // Slow link: the tap shows at once, not when the server answers.
        var client = new FakeSignalkClient();
        client.Connect();
        client.Data.ApplyCourseNextPointPosition(54.6, 11.3);
        var api = new GatedCourseApi();
        var flow = Plotter.StopOf(api, client, _ => { }, new FakeTimeProvider());
        var (dim, chart) = NewDim(flow);

        var request = flow.RequestStopAsync();
        dim.Sync();
        await Assert.That(Stopping(chart)).IsEquivalentTo(new[] { true }, CollectionOrdering.Matching);

        api.Answer.SetResult(ApiResult.Fail("refused"));
        await request;
        dim.Sync();
        await Assert.That(Stopping(chart)).IsEquivalentTo(new[] { true, false }, CollectionOrdering.Matching);
    }

    private sealed class GatedCourseApi : ICourseApi
    {
        public Task<ApiResult> SetAutoAdvanceAsync(RouteAdvanceMode mode, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult<ServerCourse>> GetCourseAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public TaskCompletionSource<ApiResult> Answer { get; } = new();
        public Task<ApiResult> ClearAsync(CancellationToken ct = default) => Answer.Task;
        public Task<ApiResult> SetDestinationAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ApiResult> SetDestinationPositionAsync(double lat, double lon, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ApiResult> SetActiveRouteAsync(string routeId, int p = 0, bool r = false, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ApiResult> ReplaceActiveRouteAsync(string routeId, int pointIndex, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> RestartAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetPointIndexAsync(int p, CancellationToken ct = default) => throw new NotImplementedException();
    }

    [Test]
    public async Task Chart_Opened_Without_A_Stop_Pushes_Nothing()
    {
        var (flow, _, _) = NewFlow();
        var (dim, chart) = NewDim(flow);

        dim.Sync();

        await Assert.That(Stopping(chart)).IsEmpty();
    }

    [Test]
    public async Task Repeated_Syncs_Push_Only_A_Change()
    {
        var (flow, client, _) = NewFlow();
        client.Data.ApplyCourseNextPointPosition(54.6, 11.3);
        var (dim, chart) = NewDim(flow);

        await flow.RequestStopAsync();
        dim.Sync();
        dim.Sync();
        await flow.SupersedeWithAsync(() => Task.FromResult(ApiResult.Ok));
        dim.Sync();
        dim.Sync();

        await Assert.That(Stopping(chart)).IsEquivalentTo(new[] { true, false }, CollectionOrdering.Matching);
    }
}
