using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the value column of the Paths page's Weather group: what the
/// helm reads about the provider, the held forecast and the warnings.
/// </summary>
public class PathsWeatherTests
{
    [Test]
    public async Task ProvidersValue()
    {
        var store = new WeatherForecastStore();
        await Assert.That(Paths.WeatherProvidersValue(store)).IsNull();

        store.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo");
        await Assert.That(Paths.WeatherProvidersValue(store)).IsEqualTo("OpenMeteo");

        store.ApplyAvailability(WeatherAvailability.NoProvider, null);
        await Assert.That(Paths.WeatherProvidersValue(store)).IsEqualTo("none installed");

        store.ApplyAvailability(WeatherAvailability.NoWeatherApi, null);
        await Assert.That(Paths.WeatherProvidersValue(store)).Contains("2.10");

        store.ApplyFailure(WeatherFailure.Auth, null);
        await Assert.That(Paths.WeatherProvidersValue(store)).IsEqualTo("needs login");
    }

    [Test]
    public async Task ForecastValue_SpanAndFetchTime()
    {
        var store = new WeatherForecastStore();
        await Assert.That(Paths.WeatherForecastValue(store, TestClock.FixedUtcNow, TimeZoneInfo.Utc)).IsNull();

        store.ApplyForecast(new WeatherPointForecast(47, 8, TestClock.FixedUtcNow,
            Enumerable.Range(0, 36).Select(h => new WeatherPoint(TestClock.FixedUtcNow.AddHours(h))).ToList()));

        await Assert.That(Paths.WeatherForecastValue(store, TestClock.FixedUtcNow, TimeZoneInfo.Utc))
            .IsEqualTo("36 h, fetched 12:00");
    }

    [Test]
    public async Task WarningsValue()
    {
        var store = new WeatherForecastStore();
        store.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo");
        await Assert.That(Paths.WeatherWarningsValue(store)).IsNull();

        store.ApplyWarningsUnsupported();
        await Assert.That(Paths.WeatherWarningsValue(store)).IsEqualTo("not provided by OpenMeteo");

        store.ApplyWarnings([], TestClock.FixedUtcNow);
        await Assert.That(Paths.WeatherWarningsValue(store)).IsEqualTo("none");

        store.ApplyWarnings([new WeatherWarning(null, null, "Gale", null, null, "a"),
            new WeatherWarning(null, null, "Fog", null, null, "b")], TestClock.FixedUtcNow);
        await Assert.That(Paths.WeatherWarningsValue(store)).IsEqualTo("2 active");
    }
}
