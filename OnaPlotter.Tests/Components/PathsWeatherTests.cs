using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the value column of the Paths page's Weather and Tidal current
/// groups: what the helm reads about the provider, what is held and the
/// warnings.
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
    public async Task TidalCurrentValue_PlacesAndFetchTime()
    {
        var api = new FakeCurrentsApi();
        var source = new TidalCurrentSource(api, new FakeBaseUrl(), new FakeTimeProvider(TestClock.FixedUtcNow));
        await Assert.That(Paths.TidalCurrentValue(source, TestClock.FixedUtcNow, TimeZoneInfo.Utc)).IsNull();

        await source.GetAsync(new CurrentBox(54, 55, 10, 1, 100), TestClock.FixedUtcNow);
        await Assert.That(Paths.TidalCurrentValue(source, TestClock.FixedUtcNow, TimeZoneInfo.Utc))
            .IsEqualTo("1 place, fetched 12:00");

        api.Grid = (_, _) => FakeCurrentsApi.Ok(new TidalCurrent(54.3, 10.1, 1, 1), new TidalCurrent(54.4, 10.1, 1, 1));
        await source.GetAsync(new CurrentBox(54, 55, 10, 1, 100), TestClock.FixedUtcNow);
        await Assert.That(Paths.TidalCurrentValue(source, TestClock.FixedUtcNow, TimeZoneInfo.Utc))
            .IsEqualTo("2 places, fetched 12:00");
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
