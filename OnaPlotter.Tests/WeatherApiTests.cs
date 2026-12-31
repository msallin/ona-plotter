using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// The SignalK Weather API wire contract: the URLs each call hits,
/// the record shapes the provider plugins actually send (open-meteo with
/// and without marine data, openweather's warnings), tolerance for nulls
/// and junk, and how a failed response is classified.
/// </summary>
public class WeatherApiTests
{
    // Shape of @signalk/open-meteo-provider 1.4.1 when the marine API
    // answered: water.* present, values may be null, no precipitation.
    private const string OpenMeteoWithMarine = """
        [{"date": "2026-12-13T13:00:00.000Z", "type": "point", "description": "Overcast",
          "outside": {"feelsLikeTemperature": 280.1, "temperature": 284.15, "dewPointTemperature": 280.0,
                      "cloudCover": 0.9, "pressure": 101320, "absoluteHumidity": 0.8, "horizontalVisibility": 24140},
          "water": {"waveSignificantHeight": 1.2, "waveDirection": 4.5, "wavePeriod": 7.1,
                    "swellHeight": 0.8, "swellDirection": null, "swellPeriod": 9.5},
          "wind": {"speedTrue": 7.4, "directionTrue": 4.01, "gust": 11.2}},
         {"date": "2026-12-13T12:00:00.000Z", "type": "point", "description": "",
          "outside": {"temperature": 284.0, "pressure": 101410, "cloudCover": null},
          "water": {"waveSignificantHeight": 1.1, "waveDirection": 4.4, "wavePeriod": 7.0},
          "wind": {"speedTrue": 6.9, "directionTrue": 3.9, "gust": 10.1}}]
        """;

    // Same provider when the marine API failed: water omitted entirely.
    private const string OpenMeteoNoMarine = """
        [{"date": "2026-12-13T12:00:00.000Z", "type": "point",
          "outside": {"temperature": 284.0, "pressure": 101410},
          "wind": {"speedTrue": 6.9, "directionTrue": 3.9, "gust": null}}]
        """;

    private static IReadOnlyList<WeatherPoint> ParsePoints(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return WeatherApi.ParsePointForecast(doc.RootElement);
    }

    private static IReadOnlyList<WeatherWarning> ParseWarnings(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return WeatherApi.ParseWarnings(doc.RootElement);
    }

    private static IReadOnlyList<WeatherProvider> ParseProviders(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return WeatherApi.ParseProviders(doc.RootElement);
    }

    private static (WeatherApi Api, List<string> Urls) Build(HttpStatusCode status, string body)
    {
        var urls = new List<string>();
        var http = ApiTestHelpers.MockClient(req =>
        {
            urls.Add(req.RequestUri!.ToString());
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        });
        return (new WeatherApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<WeatherApi>.Instance), urls);
    }

    // --- Point forecast -------------------------------------------------

    [Test]
    public async Task ParsePointForecast_OpenMeteoWithMarine_SortsAndMapsEveryGroup()
    {
        var points = ParsePoints(OpenMeteoWithMarine);

        await Assert.That(points.Count).IsEqualTo(2);
        // Sorted ascending although the wire order was not.
        await Assert.That(points[0].TimeUtc).IsEqualTo(new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc));
        var p = points[1];
        await Assert.That(p.WindSpeedMs).IsEqualTo(7.4);
        await Assert.That(p.WindDirectionRad).IsEqualTo(4.01);
        await Assert.That(p.GustMs).IsEqualTo(11.2);
        await Assert.That(p.PressurePa).IsEqualTo(101320);
        await Assert.That(p.WaveHeightM).IsEqualTo(1.2);
        await Assert.That(p.WavePeriodS).IsEqualTo(7.1);
        await Assert.That(p.SwellHeightM).IsEqualTo(0.8);
        await Assert.That(p.SwellPeriodS).IsEqualTo(9.5);
        // JSON null reads as absent.
        await Assert.That(p.PrecipitationM).IsNull();
        await Assert.That(p.PressureTendency).IsNull();
        await Assert.That(points[0].PressurePa).IsEqualTo(101410);
    }

    [Test]
    public async Task ParsePointForecast_WithoutWater_LeavesWavesNull()
    {
        var p = ParsePoints(OpenMeteoNoMarine).Single();

        await Assert.That(p.WaveHeightM).IsNull();
        await Assert.That(p.WavePeriodS).IsNull();
        await Assert.That(p.GustMs).IsNull();
        await Assert.That(p.WindSpeedMs).IsEqualTo(6.9);
    }

    [Test]
    public async Task ParsePointForecast_OpenWeatherShape_ReadsPrecipitationAndTendency()
    {
        var p = ParsePoints("""
            [{"date": "2026-12-13T12:00:00Z", "type": "point",
              "outside": {"pressure": 100900, "pressureTendency": "decreasing", "precipitationVolume": 0.0004},
              "wind": {"speedTrue": 12.0, "directionTrue": 3.14}}]
            """).Single();

        await Assert.That(p.PrecipitationM).IsEqualTo(0.0004);
        await Assert.That(p.PressureTendency).IsEqualTo(WeatherTendency.Falling);
    }

    [Test]
    [Arguments("steady", WeatherTendency.Steady)]
    [Arguments("increasing", WeatherTendency.Rising)]
    [Arguments("decreasing", WeatherTendency.Falling)]
    [Arguments("not available", null)]
    [Arguments("rising", null)]
    public async Task ParsePointForecast_PressureTendencyVocabulary(string wire, WeatherTendency? expected)
    {
        var p = ParsePoints($$$"""[{"date": "2026-12-13T12:00:00Z", "outside": {"pressureTendency": "{{{wire}}}"}}]""").Single();
        await Assert.That(p.PressureTendency).IsEqualTo(expected);
    }

    [Test]
    public async Task ParsePointForecast_SkipsUnplaceableAndJunkRecords()
    {
        var points = ParsePoints("""
            [{"date": "13/12/2026 12:00", "wind": {"speedTrue": 1}},
             {"wind": {"speedTrue": 2}},
             {"date": null},
             42, "x", null,
             {"date": "2026-12-13T12:00:00Z", "wind": "calm", "outside": [1, 2],
              "water": {"waveSignificantHeight": "1.2"}}]
            """);

        // Only the record with a parseable date survives; groups of the
        // wrong kind and non-numeric values read as absent.
        var p = points.Single();
        await Assert.That(p.WindSpeedMs).IsNull();
        await Assert.That(p.PressurePa).IsNull();
        await Assert.That(p.WaveHeightM).IsNull();
    }

    [Test]
    public async Task ParsePointForecast_EmptyArray_IsEmpty()
    {
        await Assert.That(ParsePoints("[]").Count).IsEqualTo(0);
    }

    [Test]
    public async Task GetPointForecastAsync_HitsTheDefaultProviderAtThePosition()
    {
        var (api, urls) = Build(HttpStatusCode.OK, OpenMeteoNoMarine);

        var r = await api.GetPointForecastAsync(47.5, 8.25, 36);

        await Assert.That(urls.Single()).IsEqualTo(
            ApiTestHelpers.TestBase + "/signalk/v2/api/weather/forecasts/point?lat=47.50000&lon=8.25000&count=36");
        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Value!.Count).IsEqualTo(1);
    }

    [Test]
    public async Task GetPointForecastAsync_MalformedBody_IsATransientFailure()
    {
        var (api, _) = Build(HttpStatusCode.OK, "<html>proxy error</html>");

        var r = await api.GetPointForecastAsync(47.5, 8.25, 36);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.StatusCode).IsNull();
        await Assert.That(WeatherApi.ClassifyFailure(r.StatusCode, r.Error)).IsEqualTo(WeatherFailure.Transient);
    }

    [Test]
    public async Task GetPointForecastAsync_ProviderThrew_CarriesTheRouterMessage()
    {
        // signalk-server answers a provider exception with 400 and the
        // exception's message in the standard error envelope.
        var (api, _) = Build(HttpStatusCode.BadRequest,
            """{"statusCode": 400, "state": "FAILED", "message": "fetching / parsing weather data!"}""");

        var r = await api.GetPointForecastAsync(47.5, 8.25, 36);

        await Assert.That(r.StatusCode).IsEqualTo(400);
        await Assert.That(r.Error).IsEqualTo("fetching / parsing weather data!");
        await Assert.That(WeatherApi.ClassifyFailure(r.StatusCode, r.Error)).IsEqualTo(WeatherFailure.ProviderError);
    }

    // --- Providers ------------------------------------------------------

    [Test]
    public async Task ParseProviders_AnIdThatIsNoText_LeavesTheProviderItsName()
    {
        var list = ParseProviders("""{"\ud800":{"name":"OpenMeteo"},"\udc00":{}}""");

        await Assert.That(list).IsEquivalentTo([new WeatherProvider("OpenMeteo", false)]);
    }

    [Test]
    public async Task ParseProviders_ServerRegistryShape()
    {
        var list = ParseProviders("""
            {"@signalk/open-meteo-provider": {"name": "OpenMeteo", "isDefault": true},
             "signalk-openweather-provider": {"name": "OpenWeather", "isDefault": false},
             "nameless": {},
             "junk": 3}
            """);

        await Assert.That(list.Count).IsEqualTo(3);
        await Assert.That(list[0]).IsEqualTo(new WeatherProvider("OpenMeteo", true));
        await Assert.That(list[1].IsDefault).IsFalse();
        // No name: the plugin id stands in.
        await Assert.That(list[2]).IsEqualTo(new WeatherProvider("nameless", false));
    }

    [Test]
    public async Task GetProvidersAsync_HitsTheRegistry_WhichIsEmptyWithoutAProvider()
    {
        var (api, urls) = Build(HttpStatusCode.OK, "{}");

        var r = await api.GetProvidersAsync();

        await Assert.That(urls.Single()).IsEqualTo(ApiTestHelpers.TestBase + "/signalk/v2/api/weather/_providers");
        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Value!.Count).IsEqualTo(0);
    }

    [Test]
    public async Task GetProvidersAsync_404_IsAServerWithoutTheWeatherApi()
    {
        var (api, _) = Build(HttpStatusCode.NotFound, "Cannot GET /signalk/v2/api/weather/_providers");

        var r = await api.GetProvidersAsync();

        await Assert.That(WeatherApi.ClassifyFailure(r.StatusCode, r.Error)).IsEqualTo(WeatherFailure.ServerTooOld);
    }

    // --- Warnings -------------------------------------------------------

    [Test]
    public async Task ParseWarnings_ServerApiExample()
    {
        var w = ParseWarnings("""
            [{"startTime": "2024-05-03T05:00:00.259Z", "endTime": "2024-05-03T08:00:00.702Z",
              "details": "Strong wind warning.", "source": "MyWeatherService", "type": "Warning"}]
            """).Single();

        await Assert.That(w.StartUtc).IsEqualTo(new DateTime(2024, 5, 3, 5, 0, 0, 259, DateTimeKind.Utc));
        await Assert.That(w.EndUtc).IsEqualTo(new DateTime(2024, 5, 3, 8, 0, 0, 702, DateTimeKind.Utc));
        await Assert.That(w.Type).IsEqualTo("Warning");
        await Assert.That(w.Details).IsEqualTo("Strong wind warning.");
        await Assert.That(w.Source).IsEqualTo("MyWeatherService");
        await Assert.That(w.Key.Length).IsEqualTo(16);
    }

    [Test]
    public async Task ParseWarnings_OpenWeatherShape_EndEqualsStartAndNullFields()
    {
        // signalk-openweather-provider 1.0.4 builds endTime from the
        // alert's start, and maps missing fields to null / "".
        var list = ParseWarnings("""
            [{"startTime": "2026-12-13T06:00:00.000Z", "endTime": "2026-12-13T06:00:00.000Z",
              "details": "Gale force winds expected.", "source": null, "type": "Gale warning"},
             {"startTime": "", "endTime": "", "details": null, "source": "NWS", "type": "Small craft advisory"}]
            """);

        await Assert.That(list.Count).IsEqualTo(2);
        await Assert.That(list[0].EndUtc).IsEqualTo(list[0].StartUtc);
        await Assert.That(list[0].Source).IsNull();
        await Assert.That(list[1].StartUtc).IsNull();
        await Assert.That(list[1].EndUtc).IsNull();
        await Assert.That(list[1].Details).IsNull();
        await Assert.That(list[1].Type).IsEqualTo("Small craft advisory");
    }

    [Test]
    public async Task ParseWarnings_SkipsEmptyAndDuplicateEntries()
    {
        var list = ParseWarnings("""
            [{"type": null, "details": "  "},
             {"type": "Gale", "details": "Strong wind.", "startTime": "2026-12-13T06:00:00Z"},
             {"type": "gale ", "details": "strong   WIND.", "startTime": "2026-12-13T06:00:00Z"},
             7, null]
            """);

        await Assert.That(list.Count).IsEqualTo(1);
        await Assert.That(list[0].Type).IsEqualTo("Gale");
    }

    [Test]
    public async Task WarningKey_IsStableAcrossWhitespaceAndCase_AndChangesOnReissue()
    {
        string a = WeatherApi.WarningKey("Gale", "2026-12-13T05:00:00Z", "", "Strong  WIND warning.");
        string b = WeatherApi.WarningKey("gale ", "2026-12-13T05:00:00Z", "", "strong wind warning.");
        string reissued = WeatherApi.WarningKey("Gale", "2026-12-13T11:00:00Z", "", "Strong wind warning.");

        await Assert.That(a).IsEqualTo(b);
        await Assert.That(reissued).IsNotEqualTo(a);
        // A stored snooze is keyed on this string: the hash must stay the same.
        await Assert.That(WeatherApi.WarningKey(null, "", "", null)).IsEqualTo("9be30a196b51e8bb");
    }

    [Test]
    public async Task WarningKey_TellsWordsApart()
    {
        string Key(string details) => WeatherApi.WarningKey("Gale", "", "", details);

        await Assert.That(Key(" Strong \n  wind ")).IsEqualTo(Key("strong wind"));
        await Assert.That(Key("strong wind")).IsNotEqualTo(Key("strongwind"));
        await Assert.That(Key("strong wind")).IsNotEqualTo(Key("light airs"));
        // Of the text with one blank between its words.
        await Assert.That(Key("  Strong \n  wind")).IsEqualTo("e771523ebfd4d4c9");
    }

    [Test]
    public async Task ParseWarnings_AMissingTimeKeysLikeAnEmptyOne()
    {
        var w = ParseWarnings("""[{"type": "Gale", "details": "Strong wind."}]""").Single();

        await Assert.That(w.Key).IsEqualTo(WeatherApi.WarningKey("Gale", "", "", "Strong wind."));
    }

    [Test]
    public async Task WarningKey_OnlyTheFirst64CharactersOfDetailsCount()
    {
        string head = new('x', 64);
        await Assert.That(WeatherApi.WarningKey("t", "", "", head + "tail one"))
            .IsEqualTo(WeatherApi.WarningKey("t", "", "", head + "a different tail"));
    }

    [Test]
    public async Task GetWarningsAsync_OpenMeteoThrows_IsAProviderError()
    {
        // open-meteo's getWarnings throws new Error('open-meteo').
        var (api, urls) = Build(HttpStatusCode.BadRequest,
            """{"statusCode": 400, "state": "FAILED", "message": "open-meteo"}""");

        var r = await api.GetWarningsAsync(47.5, 8.25);

        await Assert.That(urls.Single()).IsEqualTo(
            ApiTestHelpers.TestBase + "/signalk/v2/api/weather/warnings?lat=47.50000&lon=8.25000");
        await Assert.That(WeatherApi.ClassifyFailure(r.StatusCode, r.Error)).IsEqualTo(WeatherFailure.ProviderError);
    }

    // --- Failure classification -----------------------------------------

    [Test]
    [Arguments(400, "No providers registered!", WeatherFailure.NoProvider)]
    [Arguments(400, "Default provider not found!", WeatherFailure.NoProvider)]
    [Arguments(400, "open-meteo", WeatherFailure.ProviderError)]
    [Arguments(400, "Invalid position data!", WeatherFailure.ProviderError)]
    [Arguments(400, null, WeatherFailure.ProviderError)]
    [Arguments(404, "Not Found", WeatherFailure.ServerTooOld)]
    [Arguments(401, null, WeatherFailure.Auth)]
    [Arguments(403, "Unauthorized", WeatherFailure.Auth)]
    [Arguments(500, "Weather provider error!", WeatherFailure.Transient)]
    [Arguments(502, null, WeatherFailure.Transient)]
    [Arguments(null, "request timed out", WeatherFailure.Transient)]
    public async Task ClassifyFailure_Matrix(int? status, string? error, WeatherFailure expected)
    {
        await Assert.That(WeatherApi.ClassifyFailure(status, error)).IsEqualTo(expected);
    }

    [Test]
    public async Task GetWarningsAsync_ReadsTheWarningsAtThePosition()
    {
        var (api, urls) = Build(HttpStatusCode.OK, """[{"type": "Gale"}]""");

        var result = await api.GetWarningsAsync(47.5, 8.5);

        await Assert.That(result.Value!.Single().StartUtc).IsNull();
        await Assert.That(urls.Single()).Contains("/signalk/v2/api/weather/warnings?lat=47.50000&lon=8.50000");
    }

    [Test]
    public async Task ABodyOfAnotherKind_IsMalformed()
    {
        await Assert.That(() => ParsePoints("""{"statusCode": 200}""")).Throws<JsonException>();
        await Assert.That(() => ParseProviders("[]")).Throws<JsonException>();
        await Assert.That(() => ParseWarnings("{}")).Throws<JsonException>();
    }

    [Test]
    public async Task TheSameForecastAgain_IsNoChange_ALaterFetchIsOne()
    {
        var fetched = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        WeatherPointForecast Forecast(DateTime at) => new(47, 8, at, ParsePoints(OpenMeteoNoMarine));

        await Assert.That(Forecast(fetched)).IsEqualTo(Forecast(fetched));
        await Assert.That(Forecast(fetched).GetHashCode()).IsEqualTo(Forecast(fetched).GetHashCode());
        await Assert.That(Forecast(fetched.AddMinutes(1))).IsNotEqualTo(Forecast(fetched));
        // For another place it is another forecast.
        await Assert.That(Forecast(fetched) with { Latitude = 48 }).IsNotEqualTo(Forecast(fetched));
        await Assert.That(Forecast(fetched) with { Longitude = 9 }).IsNotEqualTo(Forecast(fetched));
        await Assert.That(Forecast(fetched).Equals(null)).IsFalse();
    }
}
