using System.Net;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Bench;

namespace OnaPlotter.Tests.Bench;

/// <summary>
/// Pins the results card's headline rows (<see cref="BenchSummary"/>) and
/// the upload to the server's application data (<see cref="BenchResultApi"/>).
/// </summary>
public class BenchSummaryTests
{
    private static BenchResult Loop() => new()
    {
        Engine = "leaflet",
        Page = BenchPage.History,
        Mode = BenchRunMode.Loop,
        Device = "helm-ipad",
        Build = new BenchBuild("abc1234", "Release", BenchRuntime.Aot),
        SwState = BenchSwState.Warm,
        StartedUtc = TestClock.FixedUtcNow,
        Viewport = new BenchViewport(1366, 1024, 2),
        Frames = new FrameStats(3300, 5000, 55000, 59.94, 52.1, 3, 1, 1.09),
        InputToPhoton = new InputToPhotonStats(new LatencyStats(20, 0, 18, 24.4, 30),
            new LatencyStats(17, 3, 20, null, 40, P95Failed: true)),
        AlarmEvalMaxMs = 4.26,
        ColdStartMs = 1830.4,
        ZoomJumpFirstFullFrameMs = null,
        RadarOverlaysLive = false,
        MemorySamples = [new MemorySample(1, null, 60L * 1024 * 1024, null, 80L * 1024 * 1024)],
    };

    private static Dictionary<string, string> Rows(BenchResult r) =>
        BenchSummary.Rows(r).ToDictionary(row => row.Label, row => row.Value);

    [Test]
    public async Task Loop_Shows_The_Threshold_Rows()
    {
        var rows = Rows(Loop());
        await Assert.That(rows["FPS p50 / p5"]).IsEqualTo("59.9 / 52.1");
        await Assert.That(rows["Long frames > 100 ms / min"]).IsEqualTo("1.1");
        await Assert.That(rows["Pan p95"]).IsEqualTo("24 ms");
        await Assert.That(rows["Pinch p95"]).IsEqualTo("FAILED: 3 of 20 timed out");
        await Assert.That(rows["Alarm evaluation max"]).IsEqualTo("4.3 ms");
        await Assert.That(rows["Cold start"]).IsEqualTo("1830 ms (SW warm)");
        await Assert.That(rows["Zoom jump, 3 levels"]).IsEqualTo("not measured");
        await Assert.That(rows["Memory at end"]).IsEqualTo("80 MB JS heap, 60 MB textures");
        await Assert.That(rows["Radar painting"]).IsEqualTo("no");
        await Assert.That(rows.ContainsKey("Context loss")).IsFalse();
        await Assert.That(rows.ContainsKey("Console errors")).IsFalse();
        await Assert.That(rows.ContainsKey("Previous run")).IsFalse();
    }

    [Test]
    public async Task Warnings_Show_When_There_Is_Something_To_Warn_About()
    {
        var r = Loop() with
        {
            Frames = Loop().Frames! with { Truncated = true },
            ConsoleErrors = 2,
            PreviousRunInterruptedUtc = TestClock.FixedUtcNow.AddMinutes(-10),
            MemorySamples = [new MemorySample(30, null, null, null)],
        };
        var rows = Rows(r);
        await Assert.That(rows["Frames"]).StartsWith("TRUNCATED");
        await Assert.That(rows["Console errors"]).IsEqualTo("2");
        await Assert.That(rows["Previous run"]).Contains("did not finish");
        await Assert.That(rows["Memory at end"]).IsEqualTo("enter the process memory below");
    }

    [Test]
    public async Task Context_Loss_Reads_Not_Applicable_Or_The_Worst_Cycle()
    {
        var ctx = Loop() with { Mode = BenchRunMode.CtxLoss, Frames = null, InputToPhoton = null };
        await Assert.That(Rows(ctx with { ContextLossApplicable = false })["Context loss"])
            .IsEqualTo("not applicable (no GPU context)");
        await Assert.That(Rows(ctx with
        {
            ContextLossApplicable = true,
            ContextLoss = [new(120, 900, null, null), new(80, 1400, null, null), new(null, null, null, null)],
        })["Context loss"]).IsEqualTo("3 cycles: fallback max 120 ms, full picture max 1400 ms, 1 never came back");
        await Assert.That(Rows(ctx with { ContextLossApplicable = true })["Context loss"]).IsEqualTo("not measured");
        await Assert.That(Rows(ctx).ContainsKey("FPS p50 / p5")).IsFalse();
    }

    [Test]
    public async Task Post_Goes_To_The_Users_Application_Data_Under_The_File_Stem()
    {
        HttpRequestMessage? sent = null;
        string? body = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            sent = req;
            body = req.Content!.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = new BenchResultApi(http, ApiTestHelpers.FixedBaseUrl("http://boat.local:3000"));

        var outcome = await api.PostAsync(Loop(), "{\"schema\":\"ona-bench/1\"}");

        await Assert.That(outcome).IsEqualTo(BenchPostOutcome.Posted);
        await Assert.That(sent!.Method).IsEqualTo(HttpMethod.Post);
        await Assert.That(sent.RequestUri!.ToString()).IsEqualTo(
            "http://boat.local:3000/signalk/v1/applicationData/user/onaplotter-bench/1.0/leaflet-helm-ipad-2025-01-01-history-loop-r1");
        await Assert.That(sent.Content!.Headers.ContentType!.MediaType).IsEqualTo("application/json");
        await Assert.That(body).IsEqualTo("{\"schema\":\"ona-bench/1\"}");
    }

    [Test]
    [Arguments(HttpStatusCode.Unauthorized, BenchPostOutcome.NotSignedIn)]
    [Arguments(HttpStatusCode.Forbidden, BenchPostOutcome.NotSignedIn)]
    [Arguments(HttpStatusCode.NotFound, BenchPostOutcome.Failed)]
    [Arguments(HttpStatusCode.InternalServerError, BenchPostOutcome.Failed)]
    public async Task Post_Says_Why_It_Did_Not_Land(HttpStatusCode status, BenchPostOutcome expected)
    {
        var api = new BenchResultApi(ApiTestHelpers.MockClient(_ => new HttpResponseMessage(status)),
            ApiTestHelpers.FixedBaseUrl());
        await Assert.That(await api.PostAsync(Loop(), "{}")).IsEqualTo(expected);
    }

    [Test]
    public async Task Post_Without_A_Server_Or_In_Time_Fails_Quietly()
    {
        var down = new BenchResultApi(ApiTestHelpers.MockClient(_ => throw new HttpRequestException("no route")),
            ApiTestHelpers.FixedBaseUrl());
        await Assert.That(await down.PostAsync(Loop(), "{}")).IsEqualTo(BenchPostOutcome.Failed);

        var slow = new BenchResultApi(ApiTestHelpers.MockClient(_ => throw new TaskCanceledException("timeout")),
            ApiTestHelpers.FixedBaseUrl());
        await Assert.That(await slow.PostAsync(Loop(), "{}")).IsEqualTo(BenchPostOutcome.Failed);
    }

    [Test]
    public async Task Post_Cancelled_By_The_Page_Throws()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var api = new BenchResultApi(ApiTestHelpers.MockClient(_ => new HttpResponseMessage(HttpStatusCode.OK)),
            ApiTestHelpers.FixedBaseUrl());
        await Assert.That(() => api.PostAsync(Loop(), "{}", cts.Token)).Throws<OperationCanceledException>();
    }
}
