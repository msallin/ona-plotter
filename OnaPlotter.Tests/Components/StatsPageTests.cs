using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.State;
using OnaPlotter.Utilities;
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

    private readonly FakeToastService _toasts = new();
    private BunitJSModuleInterop _files = null!;

    private BunitContext NewContext()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _files = ctx.JSInterop.SetupModule("./js/platform/fileTransfer.js");
        ctx.Services.AddSingleton<ITrackApi>(_api);
        ctx.Services.AddSingleton<IToastService>(_toasts);
        ctx.Services.AddSingleton(new ShareService(ctx.JSInterop.JSRuntime, _toasts));
        ctx.Services.AddSingleton(new StatsPageState(_time));
        ctx.Services.AddSingleton<TimeProvider>(_time);
        return ctx;
    }

    private static Task ComputeAsync(IRenderedComponent<Stats> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Compute").ClickAsync(new());

    [Test]
    [Arguments(501, "The server has no history provider", "signalk-parquet")]
    [Arguments(500, "Couldn't load the track", "no luck")]
    [Arguments(null, "No track data for this window", "default history provider")]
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
        (state.Resolution, state.Window) = ("15m", state.Window with { Preset = HistoryWindow.PresetOf("1d") });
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

    private static TrackPoint[] Sailed() =>
        [.. Enumerable.Range(0, 60).Select(i => new TrackPoint(TestClock.FixedUtcNow.AddMinutes(i - 60), 47 + i * 0.002, 8, 4,
            null, null, null, null, null))];

    [Test]
    [Arguments("no luck", "no luck")]
    [Arguments(null, "no reason given")]
    public async Task While_Computing_The_Former_Totals_Stay_Or_The_Page_Says_It_Loads(string? error, string told)
    {
        await using var ctx = NewContext();
        var answer = new TaskCompletionSource<ApiResult<TrackPoint[]>>();
        _api.Answer = ct => answer.Task.WaitAsync(ct);
        var cut = ctx.Render<Stats>();

        var first = ComputeAsync(cut);
        await Assert.That(cut.Find(".loading-state-label").TextContent).IsEqualTo("Computing totals...");
        await Assert.That(cut.FindAll(".empty-state")).IsEmpty();
        answer.SetResult(ApiResult<TrackPoint[]>.Ok(Sailed()));
        await first;

        answer = new();
        var second = ComputeAsync(cut);
        // It waits while the first one still leaves the renderer; this waits behind it.
        await cut.InvokeAsync(() => { });
        await Assert.That(Tile(cut, "Trips")).IsEqualTo("1");
        await Assert.That(cut.FindAll(".loading-state").Count).IsEqualTo(1);
        answer.SetResult(ApiResult<TrackPoint[]>.Fail(error, 500));
        await second;

        await Assert.That(Tile(cut, "Trips")).IsEqualTo("1");
        await Assert.That(_toasts.Shown.Single().Message).Contains($"former ones stay: {told}");
        _api.Answer = _ => Task.FromResult(ApiResult<TrackPoint[]>.Ok([]));
        await ComputeAsync(cut);
        await Assert.That(cut.Find(".empty-state-title").TextContent).IsEqualTo("No track data for this window");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Page_Left_During_A_Compute_Cancels_It_And_Keeps_What_It_Had(bool answersAllTheSame)
    {
        await using var ctx = NewContext();
        _api.Answer = _ => Task.FromResult(ApiResult<TrackPoint[]>.Ok(Sailed()));
        var cut = ctx.Render<Stats>();
        await ComputeAsync(cut);
        var state = ctx.Services.GetRequiredService<StatsPageState>();

        var answer = new TaskCompletionSource<ApiResult<TrackPoint[]>>();
        CancellationToken token = default;
        _api.Answer = ct =>
        {
            token = ct;
            return answersAllTheSame ? answer.Task : answer.Task.WaitAsync(ct);
        };
        var compute = ComputeAsync(cut);
        await ctx.DisposeComponentsAsync();
        var kept = state.Totals;
        answer.SetResult(ApiResult<TrackPoint[]>.Ok([]));
        await compute;

        await Assert.That(token.IsCancellationRequested).IsTrue();
        await Assert.That(kept).IsNotNull();
        await Assert.That(state.Totals).IsEqualTo(kept);
        await Assert.That((state.Failure, _toasts.Shown.Count)).IsEqualTo((null, 0));
        await Assert.That(Tile(ctx.Render<Stats>(), "Trips")).IsEqualTo("1");
    }

    [Test]
    public async Task The_Link_To_The_Trips_Names_The_Resolution_They_Were_Cut_At()
    {
        await using var ctx = NewContext();
        _api.Answer = _ => Task.FromResult(ApiResult<TrackPoint[]>.Ok(Sailed()));
        var cut = ctx.Render<Stats>();
        await ComputeAsync(cut);

        await cut.FindAll("select")[^1].ChangeAsync(new() { Value = "15m" });

        await Assert.That(cut.Find("a[href^='history?']").GetAttribute("href")).Contains("&resolution=5m&view=table");
    }

    [Test]
    public async Task A_Custom_Range_Is_Asked_For_By_Its_Ends_And_Refused_The_Wrong_Way_Round()
    {
        await using var ctx = NewContext();
        _time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("helm", TimeSpan.FromHours(2), "helm", "helm"));
        _api.Answer = _ => Task.FromResult(ApiResult<TrackPoint[]>.Ok(Sailed()));
        var cut = ctx.Render<Stats>();
        async Task EnterAsync(int field, string time) => await cut.FindAll("input[type=datetime-local]")[field].ChangeAsync(new() { Value = time });
        await cut.Find("[aria-label='Window mode']").ChangeAsync(new() { Value = "custom" });
        await EnterAsync(0, "2025-01-01T10:00");
        await EnterAsync(1, "2025-01-01T09:00");
        await Assert.That(cut.FindAll("button[disabled]").Select(b => b.TextContent.Trim())).IsEquivalentTo(["Compute"]);

        await EnterAsync(1, "2025-01-01T14:00");
        await ComputeAsync(cut);

        DateTimeOffset from = new(2025, 1, 1, 8, 0, 0, TimeSpan.Zero), to = from.AddHours(4);
        await Assert.That((_api.Asked.From, _api.Asked.To, _api.Asked.Window)).IsEqualTo((from, to, null));
        await Assert.That(Tile(cut, "Window length")).IsEqualTo("4.0\u00a0h");
    }

    [Test]
    public async Task Without_A_Trip_The_Page_Names_The_Speed_That_Would_Make_One()
    {
        await using var ctx = NewContext();
        // At rest for the whole window.
        _api.Answer = _ => Task.FromResult(ApiResult<TrackPoint[]>.Ok(
            [.. Enumerable.Range(0, 25).Select(i => new TrackPoint(
                TestClock.FixedUtcNow.AddHours(i - 24), 47, 8, 0, null, null, null, null, null))]));
        var state = ctx.Services.GetRequiredService<StatsPageState>();
        (state.Resolution, state.Window) = ("1h", state.Window with { Preset = HistoryWindow.PresetOf("1d") });
        var cut = ctx.Render<Stats>();

        await ComputeAsync(cut);

        await Assert.That(cut.Find(".alert-info code").TextContent).IsEqualTo("0.5 kn");
    }

    [Test]
    [Arguments(true, false, new[] { "Avg TWS", "Max TWS" })]
    [Arguments(false, true, new[] { "Avg AWS", "Max AWS" })]
    [Arguments(false, false, new string[0])]
    public async Task The_Wind_Is_Shown_As_Far_As_The_Server_Has_It(bool trueWind, bool apparentWind, string[] cards)
    {
        await using var ctx = NewContext();
        _api.Answer = _ => Task.FromResult(ApiResult<TrackPoint[]>.Ok([.. Sailed().Select(p => p with
        {
            WindSpeedTrue = trueWind ? 5 : null,
            WindSpeedApparent = apparentWind ? 5 : null,
            Extremes = new(WindSpeedTrueMax: trueWind ? 5 : null, WindSpeedApparentMax: apparentWind ? 5 : null),
        })]));
        var cut = ctx.Render<Stats>();

        await ComputeAsync(cut);

        await Assert.That(cut.FindAll(".page-section-header").Select(h => h.TextContent)
            .Where(title => title.EndsWith("WS", StringComparison.Ordinal))).IsEquivalentTo(cards);
        foreach (string card in cards) await Assert.That(Tile(cut, card)).StartsWith("9.7");
    }

    [Test]
    public async Task Share_Hands_Over_The_Totals_On_Screen()
    {
        await using var ctx = NewContext();
        _files.Setup<string>("shareOrCopy", _ => true).SetResult("shared");
        _api.Answer = _ => Task.FromResult(ApiResult<TrackPoint[]>.Ok(Sailed()));
        var cut = ctx.Render<Stats>();
        await ComputeAsync(cut);

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Share").ClickAsync(new());

        var totals = ctx.Services.GetRequiredService<StatsPageState>().Totals!;
        await Assert.That(_files.Invocations["shareOrCopy"].Single().Arguments[1])
            .IsEqualTo(StatsSummary.Build(totals, UnitSystem.NauticalMetric));
        await Assert.That(_toasts.Shown.Single().Message).IsEqualTo("Shared");
    }

    private static string Tile(IRenderedComponent<Stats> cut, string title) =>
        cut.FindAll(".card-body").Single(c => c.QuerySelector(".page-section-header")?.TextContent == title)
            .QuerySelector(".metric-lg")!.TextContent.Trim();
}
