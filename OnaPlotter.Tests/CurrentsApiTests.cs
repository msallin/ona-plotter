using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>The wire of the signalk-tidal-currents plugin
/// (<see cref="CurrentsApi"/>): its URL, the points it sends and what a refusal
/// means.</summary>
public class CurrentsApiTests
{
    // An answer of 0.8.0, a grid node and a station, and points that are of no use.
    private const string Grid = """
        {"time": "2026-12-26T12:00:00.000Z", "units": "u/v in m/s, east/north; direction degrees true (toward)",
         "points": [
          {"latitude": 54.3, "longitude": 10.1, "direction": 90, "u": 0.5, "v": 0, "speedKn": 0.97, "source": "grib"},
          {"latitude": 54.4, "longitude": 10.2, "direction": 217, "u": -0.3, "v": -0.4, "speedKn": 0.97, "source": "utcef", "stationId": "A1"},
          {"latitude": 54.5, "longitude": 10.3, "direction": 0, "u": 0, "v": 0, "speedKn": 0, "source": "grib"},
          {"latitude": 54.6, "longitude": null, "u": 1, "v": 1},
          {"latitude": 54.6, "longitude": 10.4, "u": "1", "v": 1},
          {"latitude": 54.6, "longitude": 10.4, "u": 1},
          7, null]}
        """;

    private static (CurrentsApi Api, List<string> Urls) Build(string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        var urls = new List<string>();
        var http = ApiTestHelpers.JsonClient(request =>
        {
            urls.Add(request.RequestUri!.PathAndQuery);
            return body;
        }, status);
        return (new CurrentsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<CurrentsApi>.Instance), urls);
    }

    private static Task<ApiResult<IReadOnlyList<TidalCurrent>>> Ask(CurrentsApi api) =>
        api.GetGridAsync(new GeoBounds(54, -0.5, 54.6000004, 10.7), new DateTime(2026, 12, 26, 9, 10, 0, DateTimeKind.Utc), 120);

    [Test]
    public async Task It_Asks_For_The_Area_And_The_Time_In_Any_Locale()
    {
        var (api, urls) = Build(Grid);
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fi-FI");
            await Ask(api);
        }
        finally { CultureInfo.CurrentCulture = before; }

        await Assert.That(urls.Single()).IsEqualTo(
            "/signalk/v2/api/currents/grid?bbox=-0.500000,54.000000,10.700000,54.600000&time=2026-12-26T09:10:00Z&maxPoints=120");
    }

    [Test]
    public async Task A_Point_Has_Its_Drift_And_Where_The_Water_Goes_And_One_Without_Is_Skipped()
    {
        var currents = (await Ask(Build(Grid).Api)).Value!;

        await Assert.That(currents.Count).IsEqualTo(3);
        await Assert.That(currents[0]).IsEqualTo(new TidalCurrent(54.3, 10.1, 0.5f, (float)(Math.PI / 2)));
        await Assert.That(currents[1].SpeedMs).IsEqualTo(0.5f).Within(1e-6f);
        // South-west: 180 + atan(3 / 4) degrees.
        await Assert.That((currents[1].DirectionRad * 180 / MathF.PI + 360) % 360).IsEqualTo(216.87f).Within(0.01f);
        await Assert.That(currents[2].SpeedMs).IsEqualTo(0f);
    }

    [Test]
    [Arguments("""{"points": []}""", true)]
    [Arguments("""{"time": "2026-12-26T12:00:00.000Z"}""", false)]
    [Arguments("""{"points": {}}""", false)]
    [Arguments("[]", false)]
    [Arguments("<html>", false)]
    public async Task No_Points_Are_An_Answer_And_Another_Body_Is_None(string body, bool ok)
    {
        var result = await Ask(Build(body).Api);
        await Assert.That((result.Success, result.Value?.Count ?? 0)).IsEqualTo((ok, 0));
    }

    [Test]
    [Arguments(404, CurrentsFailure.NoPlugin)]
    [Arguments(503, CurrentsFailure.NoData)]
    [Arguments(401, CurrentsFailure.Auth)]
    [Arguments(403, CurrentsFailure.Auth)]
    [Arguments(400, CurrentsFailure.Transient)]
    [Arguments(502, CurrentsFailure.Transient)]
    [Arguments(null, CurrentsFailure.Transient)]
    public async Task A_Refusal_Says_What_Is_Missing(int? status, CurrentsFailure failure)
    {
        await Assert.That(CurrentsApi.ClassifyFailure(status)).IsEqualTo(failure);
        if (status is not { } code) return;
        var result = await Ask(Build("{}", (HttpStatusCode)code).Api);
        await Assert.That((result.Success, result.StatusCode)).IsEqualTo((false, status));
    }
}
