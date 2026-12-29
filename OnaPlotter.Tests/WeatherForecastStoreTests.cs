using OnaPlotter.Models;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the weather store's change reporting: each Apply says whether
/// anything changed and raises <see cref="WeatherForecastStore.Changed"/>
/// exactly then, and losing the provider drops the forecast.
/// </summary>
public class WeatherForecastStoreTests
{
    private static WeatherPointForecast Forecast(double wind = 5, int minutesLater = 0) =>
        new(47, 8, TestClock.FixedUtcNow.AddMinutes(minutesLater), [new WeatherPoint(TestClock.FixedUtcNow, WindSpeedMs: wind)]);

    private static (WeatherForecastStore Store, Func<int> Raised) Create()
    {
        var store = new WeatherForecastStore();
        int raised = 0;
        store.Changed += () => raised++;
        return (store, () => raised);
    }

    [Test]
    public async Task NewStore_IsUnknownAndEmpty()
    {
        var store = new WeatherForecastStore();
        await Assert.That(store.Availability).IsEqualTo(WeatherAvailability.Unknown);
        await Assert.That(store.OwnForecast).IsNull();
        await Assert.That(store.LastFailure).IsNull();
    }

    [Test]
    public async Task ApplyAvailability_RaisesOnlyOnChange()
    {
        var (store, raised) = Create();

        await Assert.That(store.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo")).IsTrue();
        await Assert.That(store.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo")).IsFalse();
        await Assert.That(store.ApplyAvailability(WeatherAvailability.Available, "OpenWeather")).IsTrue();

        await Assert.That(raised()).IsEqualTo(2);
        await Assert.That(store.ProviderName).IsEqualTo("OpenWeather");
    }

    [Test]
    public async Task ApplyForecast_TheSameAnswer_IsNoChange_ANewFetchIs()
    {
        var (store, raised) = Create();

        await Assert.That(store.ApplyForecast(Forecast())).IsTrue();
        // A different instance with the same content.
        await Assert.That(store.ApplyForecast(Forecast())).IsFalse();
        await Assert.That(store.ApplyForecast(Forecast(wind: 6))).IsTrue();
        await Assert.That(store.ApplyForecast(Forecast(wind: 6, minutesLater: 30))).IsTrue();

        await Assert.That(raised()).IsEqualTo(3);
    }

    [Test]
    public async Task ApplyFailure_KeepsTheForecast_SuccessClearsTheFailure()
    {
        var (store, _) = Create();
        store.ApplyForecast(Forecast());

        await Assert.That(store.ApplyFailure(WeatherFailure.Transient, "timeout")).IsTrue();
        await Assert.That(store.ApplyFailure(WeatherFailure.Transient, "timeout")).IsFalse();
        await Assert.That(store.OwnForecast).IsNotNull();
        await Assert.That(store.LastFailureMessage).IsEqualTo("timeout");

        // Same forecast again, but the failure clears: still a change.
        await Assert.That(store.ApplyForecast(Forecast())).IsTrue();
        await Assert.That(store.LastFailure).IsNull();
        await Assert.That(store.LastFailureMessage).IsNull();
    }

    [Test]
    [Arguments(WeatherAvailability.NoProvider)]
    [Arguments(WeatherAvailability.NoWeatherApi)]
    [Arguments(WeatherAvailability.Unknown)]
    public async Task LosingTheProvider_DropsForecastAndName(WeatherAvailability availability)
    {
        var (store, _) = Create();
        store.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo");
        store.ApplyForecast(Forecast());

        await Assert.That(store.ApplyAvailability(availability, "ignored")).IsTrue();

        await Assert.That(store.OwnForecast).IsNull();
        await Assert.That(store.ProviderName).IsNull();
    }

    [Test]
    [Arguments(WeatherFailure.Transient)]
    [Arguments(WeatherFailure.ProviderError)]
    public async Task TheSameProviderAgain_KeepsTheForecastsFailure(WeatherFailure failure)
    {
        var (store, _) = Create();
        store.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo");
        store.ApplyFailure(failure, "no internet");

        await Assert.That(store.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo")).IsFalse();

        await Assert.That(store.LastFailure).IsEqualTo(failure);
        await Assert.That(store.LastFailureMessage).IsEqualTo("no internet");
    }

    [Test]
    [Arguments(WeatherAvailability.Available, "OpenMeteo", WeatherFailure.Auth, WeatherAvailability.Available, "OpenMeteo")]
    [Arguments(WeatherAvailability.Available, "OpenMeteo", WeatherFailure.Transient, WeatherAvailability.Available, "OpenWeather")]
    [Arguments(WeatherAvailability.Available, "OpenMeteo", WeatherFailure.Transient, WeatherAvailability.NoProvider, null)]
    [Arguments(WeatherAvailability.Unknown, null, WeatherFailure.Transient, WeatherAvailability.Available, "OpenMeteo")]
    [Arguments(WeatherAvailability.NoProvider, null, WeatherFailure.Transient, WeatherAvailability.NoProvider, null)]
    public async Task ALoginOrAnotherAnswer_ClearsTheFailure(WeatherAvailability before, string? providerBefore,
        WeatherFailure failure, WeatherAvailability after, string? providerAfter)
    {
        var (store, _) = Create();
        store.ApplyAvailability(before, providerBefore);
        store.ApplyFailure(failure, "why");

        await Assert.That(store.ApplyAvailability(after, providerAfter)).IsTrue();

        await Assert.That(store.LastFailure).IsNull();
        await Assert.That(store.LastFailureMessage).IsNull();
    }

    [Test]
    public async Task ApplyWarnings_SetsSupported_AndEveryNewFetchTimeIsAChange()
    {
        var (store, raised) = Create();
        IReadOnlyList<WeatherWarning> list = [new WeatherWarning(null, null, "Gale", null, null, "k")];

        await Assert.That(store.ApplyWarnings(list, TestClock.FixedUtcNow)).IsTrue();
        await Assert.That(store.ApplyWarnings(list, TestClock.FixedUtcNow)).IsFalse();
        await Assert.That(store.ApplyWarnings(list, TestClock.FixedUtcNow.AddMinutes(15))).IsTrue();

        await Assert.That(store.WarningsSupported).IsTrue();
        await Assert.That(raised()).IsEqualTo(2);
    }

    [Test]
    public async Task ApplyWarningsUnsupported_KeepsHeldWarnings_LosingTheProviderDropsThem()
    {
        var (store, _) = Create();
        store.ApplyAvailability(WeatherAvailability.Available, "OpenWeather");
        store.ApplyWarnings([new WeatherWarning(null, null, "Gale", null, null, "k")], TestClock.FixedUtcNow);

        await Assert.That(store.ApplyWarningsUnsupported()).IsTrue();
        await Assert.That(store.ApplyWarningsUnsupported()).IsFalse();
        await Assert.That(store.WarningsSupported).IsFalse();
        await Assert.That(store.Warnings.Count).IsEqualTo(1);

        store.ApplyAvailability(WeatherAvailability.NoProvider, null);
        await Assert.That(store.Warnings.Count).IsEqualTo(0);
        await Assert.That(store.WarningsFetchedUtc).IsNull();
        await Assert.That(store.WarningsSupported).IsNull();
    }

    [Test]
    public async Task AnotherDefaultProvider_DropsForecastAndWarnings_TheSameOneKeepsThem()
    {
        var (store, _) = Create();
        store.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo");
        store.ApplyForecast(Forecast());
        store.ApplyWarnings([new WeatherWarning(null, null, "Gale", null, null, "k")], TestClock.FixedUtcNow);

        await Assert.That(store.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo")).IsFalse();
        await Assert.That(store.OwnForecast).IsNotNull();

        await Assert.That(store.ApplyAvailability(WeatherAvailability.Available, "OpenWeather")).IsTrue();
        await Assert.That(store.OwnForecast).IsNull();
        await Assert.That(store.Warnings.Count).IsEqualTo(0);
        await Assert.That(store.WarningsFetchedUtc).IsNull();
        await Assert.That(store.ProviderName).IsEqualTo("OpenWeather");
    }
}
