using System.Net;
using System.Text.Json;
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

    private static Rig Build(Func<HttpResponseMessage> respond, NavigationData? data = null)
    {
        var urls = new List<string>();
        var http = ApiTestHelpers.MockClient(req =>
        {
            urls.Add(req.RequestUri!.ToString());
            return respond();
        });
        data ??= new NavigationData();
        Rig? rig = null;
        var seeder = new SignalkTideForecastSeeder(http, ApiTestHelpers.FixedBaseUrl(), data,
            NullLogger<SignalkTideForecastSeeder>.Instance, () => rig!.Changed++);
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
        await Assert.That(new NavigationData().ApplyTideForecast(null)).IsFalse();
    }

    [Test]
    public async Task Seed_NotFound_DropsHeldForecast()
    {
        // No provider, or signalk-tides with no station in range.
        var data = new NavigationData();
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
        var data = new NavigationData();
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
        var data = new NavigationData();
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
        var data = new NavigationData();
        var newer = Parse(ReadmeBody);
        data.ApplyTideForecast(newer);
        using var cts = new CancellationTokenSource();
        var r = Build(() =>
        {
            cts.Cancel();
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
        }, data);

        try { await r.Seeder.SeedAsync(cts.Token); }
        catch (OperationCanceledException) { }

        await Assert.That(r.Data.TideForecast).IsSameReferenceAs(newer);
        await Assert.That(r.Changed).IsEqualTo(0);
    }

    [Test]
    public async Task Seed_OkWithoutExtremes_DropsHeldForecast()
    {
        var data = new NavigationData();
        data.ApplyTideForecast(Parse(ReadmeBody));
        var r = Build(Respond(HttpStatusCode.OK, "{}"), data);

        await r.Seeder.SeedAsync(CancellationToken.None);

        await Assert.That(r.Data.TideForecast).IsNull();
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
}
