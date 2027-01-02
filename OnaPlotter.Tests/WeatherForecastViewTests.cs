using OnaPlotter.Components.Weather;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// What a forecast card shows for each store state, which records
/// become rows, which optional columns appear and the collapsed summary.
/// </summary>
public class WeatherForecastViewTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 20, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Step = TimeSpan.FromHours(3);

    private static IReadOnlyList<WeatherPoint> Hourly(int hours = 36, double? precip = null, double? waves = 1.2) =>
        Enumerable.Range(0, hours).Select(h => new WeatherPoint(
            new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc).AddHours(h),
            WindSpeedMs: 7.2, WindDirectionRad: Math.PI, GustMs: 18.0,
            PressurePa: 101300 - h * 100, PrecipitationM: precip, WaveHeightM: waves, WavePeriodS: 7)).ToList();

    private static WeatherPointForecast Forecast(IReadOnlyList<WeatherPoint>? points = null) =>
        new(47, 8, Now.AddMinutes(-20), points ?? Hourly());

    private static WeatherForecastView Build(
        WeatherAvailability availability = WeatherAvailability.Available,
        WeatherPointForecast? forecast = null,
        WeatherFailure? failure = null, string? message = null, int maxRows = 5, UnitSystem? units = null,
        (double Lat, double Lon)? boat = null) =>
        WeatherForecastView.Build("Forecast", availability, "OpenMeteo", forecast, boat, failure, message,
            Now, TimeZoneInfo.Utc, units ?? UnitSystem.NauticalMetric, maxRows, Step);

    [Test]
    public async Task Ok_ThreeHourlyRowsFromTheCurrentHour()
    {
        var view = Build(forecast: Forecast());

        await Assert.That(view.State).IsEqualTo(WeatherCardState.Ok);
        await Assert.That(view.Rows.Select(r => r.Time)).IsEquivalentTo(new[] { "12:00", "15:00", "18:00", "21:00", "14.12 00:00" });
        var first = view.Rows[0];
        await Assert.That(first.Wind).IsEqualTo("14");
        await Assert.That(first.WindFromDeg).IsEqualTo(180);
        await Assert.That(first.Gust).IsEqualTo("g35");
        await Assert.That(first.GustClass).IsEqualTo("wx-strong");
        await Assert.That(first.Pressure).IsEqualTo("1013");
        await Assert.That(first.Waves).IsEqualTo("1.2 m 7 s");
        await Assert.That(view.Footer).IsEqualTo("OpenMeteo · 12:00");
        await Assert.That(view.Message).IsNull();
        // Falling 3 hPa over three hours.
        await Assert.That(view.Summary).IsEqualTo("14\u00A0kn\u00A0180°T\u00A0g35\u00A0· ↘\u00A01013\u00A0hPa");
    }

    [Test]
    public async Task GustEqualToTheMean_EmptyCell_AndNoGustInTheSummary()
    {
        // A 12 kn gust on 12 kn of wind says nothing.
        var points = Enumerable.Range(0, 6).Select(h => new WeatherPoint(
            new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc).AddHours(h),
            WindSpeedMs: 6.2, WindDirectionRad: 37 * Math.PI / 180, GustMs: 6.2,
            PressurePa: 101900)).ToList();

        var view = Build(forecast: Forecast(points));

        await Assert.That(view.Rows[0].Gust).IsEqualTo("");
        await Assert.That(view.Rows[0].GustClass).IsEqualTo("");
        await Assert.That(view.Summary).IsEqualTo("12\u00A0kn\u00A0037°T\u00A0· →\u00A01019\u00A0hPa");
    }

    [Test]
    public async Task AColumnShows_OnceAnyRowHasSomethingForIt()
    {
        var bare = Hourly(precip: null, waves: null);
        // A provider that reports precipitation shows the column, even dry.
        var one = bare.Select((p, i) => i == 0 ? p with { WaveHeightM = 1, PrecipitationM = 0.0 } : p).ToList();

        var without = Build(forecast: Forecast(bare));
        var with = Build(forecast: Forecast(one));

        await Assert.That((without.ShowWaves, without.ShowPrecip)).IsEqualTo((false, false));
        await Assert.That((with.ShowWaves, with.ShowPrecip)).IsEqualTo((true, true));
    }

    [Test]
    public async Task WithoutAPressure_TheSummaryIsTheWindAlone()
    {
        var view = Build(forecast: Forecast(Hourly().Select(p => p with { PressurePa = null }).ToList()));

        await Assert.That(view.Summary).IsEqualTo("14\u00A0kn\u00A0180°T\u00A0g35");
    }

    [Test]
    public async Task ABoatExactlyTenKilometresFromTheForecastsPlace_IsToldSo()
    {
        var view = Build(forecast: new(0, 8, Now.AddMinutes(-20), Hourly()), failure: WeatherFailure.Transient,
            boat: (0.08993216059187305, 8));

        await Assert.That(view.Message).EndsWith("for a place 5.40 nm away");
    }

    [Test]
    public async Task PickRows_SkipsThePast_AndHonoursStepAndCap()
    {
        var points = Hourly();

        var rows = WeatherForecastView.PickRows(points, Now.AddHours(2), Step, 3);

        // 14:20 now: the 14:00 record is current (20 min ago), 13:00 is past.
        await Assert.That(rows.Select(p => p.TimeUtc.Hour)).IsEquivalentTo(new[] { 14, 17, 20 });
    }

    [Test]
    [Arguments(40, 12)]
    [Arguments(100, 15)]
    public async Task PickRows_ThreeHourlyRecords_StartAtTheOneNearestNow(int minutes, int hour)
    {
        var t0 = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        var points = Enumerable.Range(0, 5).Select(i => new WeatherPoint(t0.AddHours(3 * i))).ToList();

        var rows = WeatherForecastView.PickRows(points, t0.AddMinutes(minutes), Step, 2);

        await Assert.That(rows.Select(p => p.TimeUtc.Hour)).IsEquivalentTo(new[] { hour, hour + 3 });
    }

    [Test]
    public async Task PickRows_IrregularRecords_UseTheFirstAtLeastAStepLater()
    {
        var t0 = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        var points = new[] { 0, 2, 4, 5, 9 }.Select(h => new WeatherPoint(t0.AddHours(h))).ToList();

        var rows = WeatherForecastView.PickRows(points, t0, Step, 10);

        await Assert.That(rows.Select(p => (int)(p.TimeUtc - t0).TotalHours)).IsEquivalentTo(new[] { 0, 4, 9 });
    }

    [Test]
    public async Task NoProvider_AndNoWeatherApi_SayWhy()
    {
        var view = Build(WeatherAvailability.NoProvider);

        await Assert.That(view.State).IsEqualTo(WeatherCardState.NoProvider);
        await Assert.That(view.Message).IsEqualTo("No weather provider plugin on the Signal K server.");
        await Assert.That((view.ShowWaves, view.ShowPrecip, view.Rows.Count)).IsEqualTo((false, false, 0));
        await Assert.That(Build(WeatherAvailability.NoWeatherApi).Message!).Contains("2.10");
    }

    [Test]
    public async Task Loading_BeforeTheFirstForecast()
    {
        var view = Build();
        await Assert.That(view.State).IsEqualTo(WeatherCardState.Loading);
        await Assert.That(view.Summary).IsNull();
    }

    [Test]
    public async Task Auth_NeedsLogin_EvenWithAHeldForecast()
    {
        var view = Build(forecast: Forecast(), failure: WeatherFailure.Auth);

        await Assert.That(view.State).IsEqualTo(WeatherCardState.NeedsLogin);
        await Assert.That(view.Message).IsEqualTo("Log in to Signal K to read the forecast.");
    }

    [Test]
    public async Task FailureWithoutForecast_IsUnavailable_WithTheProvidersMessage()
    {
        var view = Build(failure: WeatherFailure.ProviderError, message: "fetching / parsing weather data!");

        await Assert.That(view.State).IsEqualTo(WeatherCardState.Unavailable);
        await Assert.That(view.Message).IsEqualTo("Forecast unavailable: fetching / parsing weather data!");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    public async Task FailureWithoutAMessage_IsAPlainSentence(string? message)
    {
        var view = Build(failure: WeatherFailure.Transient, message: message);

        await Assert.That(view.Message).IsEqualTo("Forecast unavailable.");
    }

    [Test]
    public async Task FailureWithHeldForecast_ShowsRowsAndAnOfflineNote()
    {
        var view = Build(forecast: Forecast(), failure: WeatherFailure.Transient);

        await Assert.That(view.State).IsEqualTo(WeatherCardState.Ok);
        await Assert.That(view.Rows.Count).IsEqualTo(5);
        await Assert.That(view.Message).IsEqualTo("Offline, forecast from 12:00");
        await Assert.That(view.IsOffline).IsTrue();
    }

    // The forecast is of 47 N; 0.0899 deg of latitude is 10 km.
    [Test]
    [Arguments(47.089, true, "Offline, forecast from 12:00")]
    [Arguments(47.091, true, "Offline, forecast from 12:00 for a place 5.46 nm away")]
    [Arguments(48.0, true, "Offline, forecast from 12:00 for a place 60.04 nm away")]
    [Arguments(48.0, false, null)]
    public async Task TheBoatHasLeftTheForecastsPlace_SaidOnlyWhileOffline(double boatLat, bool offline, string? message)
    {
        var view = Build(forecast: Forecast(), failure: offline ? WeatherFailure.Transient : null, boat: (boatLat, 8));

        await Assert.That(view.Message).IsEqualTo(message);
        await Assert.That(view.IsOffline).IsEqualTo(offline);
    }

    [Test]
    public async Task ForecastAllInThePast_IsEmpty()
    {
        var old = Hourly(3).Select(p => p with { TimeUtc = p.TimeUtc.AddDays(-1) }).ToList();

        var view = Build(forecast: Forecast(old));

        await Assert.That(view.State).IsEqualTo(WeatherCardState.Empty);
        await Assert.That(view.Rows.Count).IsEqualTo(0);
        await Assert.That((view.ShowWaves, view.ShowPrecip)).IsEqualTo((false, false));
        await Assert.That(view.Message).IsEqualTo("No forecast for the coming hours.");
        await Assert.That(view.Footer).IsEqualTo("OpenMeteo · 12:00");
    }
}
