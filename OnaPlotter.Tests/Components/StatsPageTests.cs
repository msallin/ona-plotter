using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.State;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Components;

/// <summary>The Stats page: the totals of the server's track, and why there
/// are none.</summary>
public sealed class StatsPageTests
{
    private sealed class HistoryApi : ITrackApi
    {
        public (DateTimeOffset? From, DateTimeOffset? To, TimeSpan? Window, TimeSpan Resolution, TrackFetchPathSet PathSet) Asked { get; private set; }
        public Func<CancellationToken, Task<ApiResult<TrackPoint[]>>> Answer { get; set; } =
            _ => Task.FromResult(ApiResult<TrackPoint[]>.Ok([]));

        public Task<ApiResult<TrackPoint[]>> GetServerTrackPointsAsync(DateTimeOffset? from, DateTimeOffset? to, TimeSpan? window,
            TimeSpan resolution, TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
            CancellationToken ct = default)
        {
            Asked = (from, to, window, resolution, pathSet);
            return Answer(ct);
        }
    }

    private readonly FakeTimeProvider _time = new(TestClock.FixedUtcNow);
    private readonly HistoryApi _api = new();

    private BunitContext NewContext()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var toasts = new FakeToastService();
        ctx.Services.AddSingleton<ITrackApi>(_api);
        ctx.Services.AddSingleton<IToastService>(toasts);
        ctx.Services.AddSingleton(new ShareService(ctx.JSInterop.JSRuntime, toasts));
        ctx.Services.AddSingleton(new StatsPageState(_time));
        ctx.Services.AddSingleton<TimeProvider>(_time);
        return ctx;
    }

    private static Task ComputeAsync(IRenderedComponent<Stats> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Compute").ClickAsync(new());

    [Test]
    [Arguments(501, "The server has no history provider", "signalk-parquet")]
    [Arguments(500, "Couldn't load the track", "no luck")]
    [Arguments(null, "No track data for this window", "navigation.position")]
    public async Task Without_A_Track_The_Page_Says_Why(int? failedWith, string title, string message)
    {
        await using var ctx = NewContext();
        if (failedWith is { } status) _api.Answer = _ => Task.FromResult(ApiResult<TrackPoint[]>.Fail("no luck", status));
        var cut = ctx.Render<Stats>();

        await ComputeAsync(cut);

        await Assert.That(cut.Find(".empty-state-title").TextContent).IsEqualTo(title);
        string shown = cut.Find(".empty-state-message").TextContent;
        await Assert.That(shown).Contains(message);
        await Assert.That(shown.Contains("plugin")).IsEqualTo(failedWith == 501);

        await ctx.DisposeComponentsAsync();
        await Assert.That(ctx.Render<Stats>().Find(".empty-state-title").TextContent).IsEqualTo(title)
            .Because("a visit elsewhere does not turn a failure into a window without data");
    }

    [Test]
    public async Task A_Compute_That_Timed_Out_Says_So_And_The_Next_One_Starts_Afresh()
    {
        await using var ctx = NewContext();
        _api.Answer = async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("not reached");
        };
        var cut = ctx.Render<Stats>();
        var compute = ComputeAsync(cut);

        _time.Advance(TimeSpan.FromSeconds(30));
        await compute;
        await Assert.That(cut.Find(".empty-state-message").TextContent).Contains("no answer within 30 s");

        _api.Answer = _ => Task.FromResult(ApiResult<TrackPoint[]>.Ok(
            [.. Enumerable.Range(0, 60).Select(i => new TrackPoint(TestClock.FixedUtcNow.AddMinutes(i - 60), 47 + i * 0.002, 8, 4,
                null, null, null, null, null, Extremes: new(SpeedOverGroundMax: 6)))]));
        await ComputeAsync(cut);
        await Assert.That(cut.FindAll(".empty-state")).IsEmpty();
        await Assert.That(_api.Asked).IsEqualTo(
            (null, null, TimeSpan.FromDays(7), TimeSpan.FromMinutes(5), TrackFetchPathSet.Stats));
        await Assert.That(Tile(cut, "Window length")).IsEqualTo("7.0\u00a0d");
        await Assert.That(Tile(cut, "Trips")).IsEqualTo("1");
        await Assert.That(Tile(cut, "Peak speed")).StartsWith("11.7");
    }

    [Test]
    public async Task Time_Without_Data_Is_Unknown_But_Not_A_Few_Missing_Rows()
    {
        await using var ctx = NewContext();
        // Under way for two hours, the server off for 15 hours, two hours more.
        // At a resolution of 15 minutes a step of half an hour is no gap.
        _api.Answer = _ => Task.FromResult(ApiResult<TrackPoint[]>.Ok(
            [.. new[] { 0, 30, 60, 90, 120, 1020, 1050, 1080, 1110, 1140 }.Select(minute => new TrackPoint(
                TestClock.FixedUtcNow.AddMinutes(minute - 1200), 47 + minute * 0.001, 8, 4, null, null, null, null, null))]));
        var state = ctx.Services.GetRequiredService<StatsPageState>();
        (state.Resolution, state.SelectedTimespan) = ("15m", "1d");
        var cut = ctx.Render<Stats>();

        await ComputeAsync(cut);

        await Assert.That(Tile(cut, "Time underway")).IsEqualTo("4.0\u00a0h");
        await Assert.That(cut.Markup).Contains("20.0\u00a0h unknown");
    }

    [Test]
    public async Task The_Days_Are_Those_Of_The_Helms_Clock()
    {
        await using var ctx = NewContext();
        // At rest from 10:30 to 11:30 UTC: midnight at the helm is at 11:00.
        _time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("helm", TimeSpan.FromHours(13), "helm", "helm"));
        _api.Answer = _ => Task.FromResult(ApiResult<TrackPoint[]>.Ok(
            [.. Enumerable.Range(0, 7).Select(i => new TrackPoint(
                TestClock.FixedUtcNow.AddMinutes(i * 10 - 90), 47, 8, 0, null, null, null, null, null))]));
        var cut = ctx.Render<Stats>();
        await ComputeAsync(cut);

        await cut.Find("[aria-expanded]").ClickAsync(new());

        var rows = cut.FindAll("tbody tr").Select(row => row.QuerySelectorAll("td"));
        await Assert.That(rows.Select(cells => (cells[0].TextContent[^10..], cells[^1].TextContent)))
            .IsEquivalentTo([("2025-01-02", "0.5\u00a0h"), ("2025-01-01", "0.5\u00a0h")], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Custom_Range_Is_Asked_For_By_Its_Ends()
    {
        await using var ctx = NewContext();
        var state = ctx.Services.GetRequiredService<StatsPageState>();
        state.RangeMode = "custom";
        var cut = ctx.Render<Stats>();

        await ComputeAsync(cut);

        await Assert.That((_api.Asked.From, _api.Asked.To, _api.Asked.Window)).IsEqualTo(
            (new DateTimeOffset(state.CustomFromLocal), new DateTimeOffset(state.CustomToLocal), null));
    }

    private static string Tile(IRenderedComponent<Stats> cut, string title) =>
        cut.FindAll(".card-body").Single(c => c.QuerySelector(".page-section-header")?.TextContent == title)
            .QuerySelector(".metric-lg")!.TextContent.Trim();
}
