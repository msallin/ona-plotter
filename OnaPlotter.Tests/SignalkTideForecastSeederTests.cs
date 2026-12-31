using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the tides-resource fetch: the wire shape signalk-tides and
/// signalk-tides-api serve, what a 404 or a network failure does to the
/// held forecast, and when the refresh loop fetches.
/// </summary>
public class SignalkTideForecastSeederTests
{
    // Shape from the signalk-tides README (also served by signalk-tides-api).
    private const string ReadmeBody = """
        {"datum": "MLLW", "units": "meters",
         "station": {"id": "noaa/9414290", "name": "San Francisco", "latitude": 37.806, "longitude": -122.465},
         "extremes": [
           {"time": "2025-03-29T00:45:00.000Z", "level": 0.025, "high": false, "low": true, "label": "Low"},
           {"time": "2025-03-29T07:20:00.000Z", "level": 1.928, "high": true, "low": false, "label": "High"}]}
        """;

    private sealed record Rig(SignalkTideForecastSeeder Seeder, NavigationData Data, List<string> Urls)
    {
        public int Changed { get; set; }
    }

    private static Rig Build(Func<HttpResponseMessage> respond, NavigationData? data = null,
        TimeProvider? time = null, ILogger<SignalkTideForecastSeeder>? log = null)
    {
        var urls = new List<string>();
        var http = ApiTestHelpers.MockClient(req =>
        {
            urls.Add(req.RequestUri!.ToString());
            return respond();
        });
        data ??= new NavigationData(TestClock.New());
        Rig? rig = null;
        var seeder = new SignalkTideForecastSeeder(http, ApiTestHelpers.FixedBaseUrl(), data,
            log ?? NullLogger<SignalkTideForecastSeeder>.Instance, () => rig!.Changed++,
            time ?? TestClock.New());
        rig = new Rig(seeder, data, urls);
        return rig;
    }

    private static Func<HttpResponseMessage> Respond(HttpStatusCode status, string body) =>
        () => new HttpResponseMessage(status) { Content = new StringContent(body) };

    private static TideForecast? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return SignalkTideForecastSeeder.Parse(doc.RootElement);
    }

    // --- Parse ----------------------------------------------------------

    [Test]
    public async Task Parse_ReadmeShape()
    {
        var f = Parse(ReadmeBody)!;

        await Assert.That(f.Datum).IsEqualTo("MLLW");
        await Assert.That(f.StationName).IsEqualTo("San Francisco");
        await Assert.That(f.Extremes.Count).IsEqualTo(2);
        await Assert.That(f.Extremes[0]).IsEqualTo(
            new TideExtreme(new DateTime(2025, 3, 29, 0, 45, 0, DateTimeKind.Utc), 0.025, IsLow: true));
        await Assert.That(f.Extremes[1].IsLow).IsFalse();
        await Assert.That(f.Extremes[0].TimeUtc.Kind).IsEqualTo(DateTimeKind.Utc);
    }

    [Test]
    public async Task Parse_SortsByTime_SkipsMalformedEntries()
    {
        var f = Parse("""
            {"extremes": [
              {"time": "2025-03-29T07:20:00Z", "level": 1.9, "low": false},
              {"time": "not a time", "level": 0.1, "low": true},
              {"time": "2025-03-29T09:00:00Z", "level": "0.1", "low": true},
              {"time": "2025-03-29T10:00:00Z", "low": true},
              42,
              {"time": "2025-03-29T00:45:00Z", "level": 0.03, "low": true}]}
            """)!;

        await Assert.That(f.Extremes.Select(e => e.Level).ToArray()).IsEquivalentTo(new[] { 0.03, 1.9 });
        await Assert.That(f.Extremes[0].TimeUtc < f.Extremes[1].TimeUtc).IsTrue();
        await Assert.That(f.Datum).IsNull();
        await Assert.That(f.StationName).IsNull();
    }

    [Test]
    public async Task Parse_LabelOnly_ReadsLow()
    {
        var f = Parse("""{"extremes":[{"time":"2025-03-29T00:45:00Z","level":0.0,"label":"Low"},{"time":"2025-03-29T07:00:00Z","level":1.0,"label":"High"}]}""")!;
        await Assert.That(f.Extremes[0].IsLow).IsTrue();
        await Assert.That(f.Extremes[1].IsLow).IsFalse();
    }

    [Test]
    [Arguments("\"low\": true", true)]
    [Arguments("\"low\": true, \"label\": \"High\"", true)]
    [Arguments("\"low\": null, \"label\": \"Low\"", true)]
    [Arguments("\"low\": \"yes\", \"label\": \"Low\"", true)]
    [Arguments("\"low\": false, \"label\": \"Low\"", false)]
    public async Task Parse_TheLowFlagCounts_AndElseTheLabel(string fields, bool low)
    {
        var f = Parse($$"""{"extremes":[{"time":"2025-03-29T00:45:00Z","level":0.0,{{fields}}}]}""")!;

        await Assert.That(f.Extremes[0].IsLow).IsEqualTo(low);
    }

    [Test]
    [Arguments("{}")]
    [Arguments("""{"extremes": []}""")]
    [Arguments("""{"extremes": {}}""")]
    [Arguments("[]")]
    [Arguments("null")]
    public async Task Parse_NoUsableExtremes_Null(string json)
    {
        await Assert.That(Parse(json)).IsNull();
    }

    // --- SeedAsync ------------------------------------------------------

    [Test]
    public async Task Seed_Ok_StoresForecast()
    {
        var r = Build(Respond(HttpStatusCode.OK, ReadmeBody));

        await r.Seeder.SeedAsync(CancellationToken.None);

        await Assert.That(r.Urls.Single()).IsEqualTo(ApiTestHelpers.TestBase + "/signalk/v2/api/resources/tides");
        await Assert.That(r.Data.TideForecast!.Extremes.Count).IsEqualTo(2);
        await Assert.That(r.Changed).IsEqualTo(1);
    }

    [Test]
    public async Task Seed_SameForecastAgain_NoChangeEvent()
    {
        // The half-hourly refetch of an unchanged prediction must not
        // re-render every page.
        var r = Build(Respond(HttpStatusCode.OK, ReadmeBody));
        await r.Seeder.SeedAsync(CancellationToken.None);
        await r.Seeder.SeedAsync(CancellationToken.None);
        await Assert.That(r.Changed).IsEqualTo(1);
    }

    [Test]
    public async Task Forecast_StructuralEquality()
    {
        var a = Parse(ReadmeBody)!;
        var b = Parse(ReadmeBody)!;
        var shifted = Parse(ReadmeBody.Replace("0.025", "0.030"))!;
        await Assert.That(a).IsEqualTo(b);
        await Assert.That(a.GetHashCode()).IsEqualTo(b.GetHashCode());
        await Assert.That(a).IsNotEqualTo(shifted);
        await Assert.That(a).IsNotEqualTo(a with { Datum = "LAT" });
        await Assert.That(new NavigationData(TestClock.New()).ApplyTideForecast(null)).IsFalse();
    }

    [Test]
    public async Task Seed_NotFound_DropsHeldForecast()
    {
        // No provider, or signalk-tides with no station in range.
        var data = new NavigationData(TestClock.New());
        data.ApplyTideForecast(Parse(ReadmeBody));
        var r = Build(Respond(HttpStatusCode.NotFound, """{"message":"No nearby stations found"}"""), data);

        await r.Seeder.SeedAsync(CancellationToken.None);

        await Assert.That(r.Data.TideForecast).IsNull();
        await Assert.That(r.Changed).IsEqualTo(1);
    }

    [Test]
    public async Task Seed_NotFound_WithoutForecast_NoChangeEvent()
    {
        var r = Build(Respond(HttpStatusCode.NotFound, ""));
        await r.Seeder.SeedAsync(CancellationToken.None);
        await Assert.That(r.Changed).IsEqualTo(0);
    }

    [Test]
    public async Task Seed_NetworkFailure_KeepsHeldForecast()
    {
        // Flaky boat wifi: the predictions held are still predictions.
        var data = new NavigationData(TestClock.New());
        var held = Parse(ReadmeBody);
        data.ApplyTideForecast(held);
        var r = Build(() => throw new HttpRequestException("network down"), data);

        await r.Seeder.SeedAsync(CancellationToken.None);

        await Assert.That(r.Data.TideForecast).IsSameReferenceAs(held);
        await Assert.That(r.Changed).IsEqualTo(0);
    }

    [Test]
    [Arguments(HttpStatusCode.InternalServerError)]
    [Arguments(HttpStatusCode.Unauthorized)]
    [Arguments(HttpStatusCode.BadGateway)]
    public async Task Seed_OtherError_KeepsHeldForecast(HttpStatusCode status)
    {
        var data = new NavigationData(TestClock.New());
        var held = Parse(ReadmeBody);
        data.ApplyTideForecast(held);
        var r = Build(Respond(status, ""), data);

        await r.Seeder.SeedAsync(CancellationToken.None);

        await Assert.That(r.Data.TideForecast).IsSameReferenceAs(held);
    }

    [Test]
    public async Task Seed_ConnectionEndedDuringRequest_LeavesForecastAlone()
    {
        // The old server's 404 lands after the connection was torn down;
        // a newer connection's forecast must survive it.
        var data = new NavigationData(TestClock.New());
        var newer = Parse(ReadmeBody);
        data.ApplyTideForecast(newer);
        using var cts = new CancellationTokenSource();
        var r = Build(() =>
        {
            cts.Cancel();
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
        }, data);

        await Assert.That(async () => await r.Seeder.SeedAsync(cts.Token)).Throws<OperationCanceledException>();

        await Assert.That(r.Data.TideForecast).IsSameReferenceAs(newer);
        await Assert.That(r.Changed).IsEqualTo(0);
    }

    [Test]
    public async Task Seed_OkWithoutExtremes_DropsHeldForecast()
    {
        var data = new NavigationData(TestClock.New());
        data.ApplyTideForecast(Parse(ReadmeBody));
        var r = Build(Respond(HttpStatusCode.OK, "{}"), data);

        await r.Seeder.SeedAsync(CancellationToken.None);

        await Assert.That(r.Data.TideForecast).IsNull();
    }

    [Test]
    [Arguments(HttpStatusCode.OK, true)]
    [Arguments(HttpStatusCode.NotFound, true)]
    [Arguments(HttpStatusCode.Unauthorized, true)]
    [Arguments(HttpStatusCode.Forbidden, true)]
    [Arguments(HttpStatusCode.RequestTimeout, false)]
    [Arguments(HttpStatusCode.TooManyRequests, false)]
    [Arguments(HttpStatusCode.InternalServerError, false)]
    [Arguments(HttpStatusCode.ServiceUnavailable, false)]
    public async Task Seed_SaysWhetherTheServerAnswered(HttpStatusCode status, bool answered)
    {
        var r = Build(Respond(status, "{}"));

        await Assert.That(await r.Seeder.SeedAsync(CancellationToken.None)).IsEqualTo(answered);
    }

    [Test]
    public async Task Seed_NoConnection_IsNoAnswer()
    {
        var r = Build(() => throw new HttpRequestException("network down"));

        await Assert.That(await r.Seeder.SeedAsync(CancellationToken.None)).IsFalse();
    }

    // --- RunAsync -------------------------------------------------------

    /// <summary>Runs the loop for <paramref name="minutes"/> on a server with a
    /// tide plugin and returns the minutes at which it asked.</summary>
    private static async Task<List<int>> AskedAt(int minutes, Func<int, HttpStatusCode> answer,
        TimerAwareFakeTimeProvider? clock = null, Action<int>? before = null,
        ILogger<SignalkTideForecastSeeder>? log = null, NavigationData? data = null)
    {
        clock ??= new TimerAwareFakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        data ??= new NavigationData(TestClock.New());
        data.Apply("environment.tide.heightNow", DeltaValue.FromNumber(1.0));
        var asked = new List<int>();
        int minute = 0;
        var r = Build(() =>
        {
            asked.Add(minute);
            return new HttpResponseMessage(answer(minute)) { Content = new StringContent("{}") };
        }, data, clock, log);
        using var cts = new CancellationTokenSource();

        var loop = r.Seeder.RunAsync(cts.Token);
        while (minute < minutes)
        {
            await clock.WaitForTimersCreatedAsync(minute + 1);
            minute++;
            before?.Invoke(minute);
            clock.Advance(SignalkTideForecastSeeder.CheckInterval);
        }
        await clock.WaitForTimersCreatedAsync(minutes + 1);
        await cts.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10));
        return asked;
    }

    [Test]
    public async Task Run_NoAnswer_AsksAgainAMinuteLater()
    {
        var asked = await AskedAt(3, m => m == 0 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);

        await Assert.That(asked).IsEquivalentTo(new[] { 0, 1 });
    }

    [Test]
    public async Task Run_AFaultOfOurOwn_IsLogged_AndItAsksAgainAMinuteLater()
    {
        var log = new RecordingLogger<SignalkTideForecastSeeder>();

        var asked = await AskedAt(3, m => m == 0 ? throw new InvalidOperationException("ours") : HttpStatusCode.OK, log: log);

        await Assert.That(asked).IsEquivalentTo(new[] { 0, 1 });
        await Assert.That(log.Entries.Count(e => e.Level >= LogLevel.Warning)).IsEqualTo(1);
    }

    [Test]
    [Arguments(HttpStatusCode.OK)]
    [Arguments(HttpStatusCode.NotFound)]
    public async Task Run_Answered_AsksAgainOnlyAfterTheRefetchInterval(HttpStatusCode status)
    {
        var asked = await AskedAt(31, _ => status);

        await Assert.That(asked).IsEquivalentTo(new[] { 0, 30 });
    }

    [Test]
    public async Task Run_AnotherStation_IsFetchedAtOnce()
    {
        var data = new NavigationData(TestClock.New());

        var asked = await AskedAt(3, _ => HttpStatusCode.OK, before: minute =>
        {
            if (minute == 2) data.ApplyString("environment.tide.stationName", "Kiel");
        }, data: data);

        await Assert.That(asked).IsEquivalentTo(new[] { 0, 2 });
    }

    [Test]
    public async Task Run_TimeAsleepCountsForTheRefetch()
    {
        var clock = new SleepingTimeProvider();

        var asked = await AskedAt(2, _ => HttpStatusCode.OK, clock, minute =>
        {
            if (minute == 2) clock.Sleeps(SignalkTideForecastSeeder.RefetchInterval);
        });

        await Assert.That(asked).IsEquivalentTo(new[] { 0, 2 });
    }

    // --- ShouldFetch ----------------------------------------------------

    [Test]
    public async Task ShouldFetch_NothingWithoutTidePlugin()
    {
        // No requests at all on a server without a tide plugin.
        await Assert.That(SignalkTideForecastSeeder.ShouldFetch(
            tidePublishing: false, fetched: false, null, null, TimeSpan.FromHours(5))).IsFalse();
    }

    [Test]
    public async Task ShouldFetch_FirstPass()
    {
        await Assert.That(SignalkTideForecastSeeder.ShouldFetch(
            tidePublishing: true, fetched: false, null, "A", TimeSpan.Zero)).IsTrue();
    }

    [Test]
    [Arguments("A", "A", 29, false)]
    [Arguments("A", "A", 30, true)]
    [Arguments("A", "B", 1, true)]
    [Arguments(null, "A", 1, true)]
    [Arguments("A", null, 1, true)]
    public async Task ShouldFetch_AfterFirst(string? fetchedFor, string? current, int minutes, bool expected)
    {
        await Assert.That(SignalkTideForecastSeeder.ShouldFetch(
            tidePublishing: true, fetched: true, fetchedFor, current, TimeSpan.FromMinutes(minutes)))
            .IsEqualTo(expected);
    }

    [Test]
    public async Task Parse_A_Broken_Text_Costs_Only_Itself()
    {
        var f = Parse("""
            {"datum": "\ud800", "station": {"name": "\ud800"},
             "extremes": [
              {"time": "\ud800", "level": 0.1, "low": true},
              {"time": "2025-03-29T00:45:00Z", "level": 0.03, "label": "\ud800"},
              {"time": "2025-03-29T07:20:00Z", "level": 1.9, "label": "Low"}]}
            """)!;

        await Assert.That(f.Extremes.Select(e => (e.Level, e.IsLow))).IsEquivalentTo(new[] { (0.03, false), (1.9, true) });
        await Assert.That((f.Datum, f.StationName)).IsEqualTo(((string?)null, (string?)null));
    }
}
