using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins when the weather poller talks to the server: nothing beyond the
/// probe while no provider is installed, the re-probe cadence, the
/// own-position refresh triggers (age, distance), backoff on failure,
/// the auth stop and the connect edge. Ticks are driven directly against
/// a <see cref="FakeTimeProvider"/>; one test runs the real loop.
/// </summary>
public class WeatherPollerTests
{
    private const double Lat = 47.0;
    private const double Lon = 8.0;

    private sealed record Rig(
        WeatherPoller Poller,
        FakeWeatherApi Api,
        WeatherForecastStore Store,
        FakeSignalkClient Client,
        FakeTimeProvider Time)
    {
        public Task Tick() => Poller.TickAsync(CancellationToken.None);
        public void Advance(TimeSpan by) => Time.Advance(by);
    }

    private static int TicksIn(TimeSpan span) => (int)(span / WeatherPoller.CheckInterval);

    private static Rig Create(bool withPosition = true, FakeTimeProvider? time = null)
    {
        time ??= new FakeTimeProvider(TestClock.FixedUtcNow);
        var api = new FakeWeatherApi();
        var store = new WeatherForecastStore();
        var client = new FakeSignalkClient();
        if (withPosition) client.Data.ApplyPosition(Lat, Lon);
        var source = new PointForecastSource(api, new PointForecastCache(time), time);
        var poller = new WeatherPoller(api, source, store, client, time, NullLogger<WeatherPoller>.Instance);
        return new Rig(poller, api, store, client, time);
    }

    // --- Probe ----------------------------------------------------------

    [Test]
    public async Task NoProviderInstalled_OnlyTheProbeIsSent_ThenRetriedEveryTenMinutes()
    {
        var rig = Create();
        rig.Api.Providers = () => FakeWeatherApi.OkProviders();

        await rig.Tick();
        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.NoProvider);

        // Ticks inside the retry window send nothing.
        for (int i = 0; i < TicksIn(WeatherPoller.ProbeRetryUnavailable) - 1; i++)
        {
            rig.Advance(WeatherPoller.CheckInterval);
            await rig.Tick();
        }
        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(1);
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(0);

        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(2);
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ServerWithoutWeatherApi_IsNoWeatherApi_AndReprobedLater()
    {
        var rig = Create();
        rig.Api.Providers = () => FakeWeatherApi.Fail<IReadOnlyList<WeatherProvider>>(404, "Not Found");

        await rig.Tick();
        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.NoWeatherApi);

        rig.Advance(WeatherPoller.ProbeRetryUnavailable);
        rig.Api.Providers = () => FakeWeatherApi.OkProviders("OpenMeteo");
        await rig.Tick();
        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.Available);
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Probe_PicksTheDefaultProvidersName()
    {
        var rig = Create();
        rig.Api.Providers = () => OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherProvider>>.Ok(
            [new WeatherProvider("a", "OpenWeather", false), new WeatherProvider("b", "OpenMeteo", true)]);

        await rig.Tick();

        await Assert.That(rig.Store.ProviderName).IsEqualTo("OpenMeteo");
    }

    [Test]
    public async Task ConnectEdge_ReprobesAtOnce()
    {
        var rig = Create();
        rig.Api.Providers = () => FakeWeatherApi.OkProviders();
        await rig.Tick();

        // The helm installed the plugin and the server restarted.
        rig.Api.Providers = () => FakeWeatherApi.OkProviders("OpenMeteo");
        rig.Client.Connect();
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();

        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(2);
        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.Available);
    }

    [Test]
    public async Task Disconnect_DoesNotReprobe()
    {
        var rig = Create();
        await rig.Tick();

        rig.Client.Disconnect();
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();

        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(1);
    }

    [Test]
    public async Task ProbeTransientFailure_BacksOffOneTwoFourMinutes()
    {
        var rig = Create();
        rig.Api.Providers = () => FakeWeatherApi.Fail<IReadOnlyList<WeatherProvider>>(null, "request timed out");
        var probeTimes = new List<TimeSpan>();
        var start = rig.Time.GetUtcNow();
        int last = 0;
        for (int i = 0; i <= TicksIn(TimeSpan.FromMinutes(7)); i++)
        {
            await rig.Tick();
            if (rig.Api.ProviderCalls != last)
            {
                last = rig.Api.ProviderCalls;
                probeTimes.Add(rig.Time.GetUtcNow() - start);
            }
            rig.Advance(WeatherPoller.CheckInterval);
        }

        await Assert.That(probeTimes).IsEquivalentTo(new[]
        {
            TimeSpan.Zero, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(7),
        });
        await Assert.That(rig.Store.LastFailure).IsEqualTo(WeatherFailure.Transient);
        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.Unknown);
    }

    [Test]
    public async Task ProbeAuthFailure_StopsUntilTheNextConnect()
    {
        var rig = Create();
        rig.Api.Providers = () => FakeWeatherApi.Fail<IReadOnlyList<WeatherProvider>>(401);

        await rig.Tick();
        for (int i = 0; i < 100; i++)
        {
            rig.Advance(WeatherPoller.CheckInterval);
            await rig.Tick();
        }
        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(1);
        await Assert.That(rig.Store.LastFailure).IsEqualTo(WeatherFailure.Auth);

        // The helm logs in; the socket reconnects with the token.
        rig.Api.Providers = () => FakeWeatherApi.OkProviders("OpenMeteo");
        rig.Client.Connect();
        await rig.Tick();
        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.Available);
        await Assert.That(rig.Store.LastFailure).IsNull();
    }

    // --- Own-position forecast ------------------------------------------

    [Test]
    public async Task Forecast_FetchedOnceAvailable_AtTheBoatsPosition()
    {
        var rig = Create();

        await rig.Tick();

        await Assert.That(rig.Api.ForecastCalls.Single()).IsEqualTo((Lat, Lon, WeatherPoller.ForecastCount));
        var own = rig.Store.OwnForecast!;
        await Assert.That(own.Latitude).IsEqualTo(Lat);
        await Assert.That(own.FetchedUtc).IsEqualTo(TestClock.FixedUtcNow);
        await Assert.That(own.Points.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Forecast_WithoutPosition_WaitsForAFix()
    {
        var rig = Create(withPosition: false);

        await rig.Tick();
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(0);

        rig.Client.Data.ApplyPosition(Lat, Lon);
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Forecast_RefreshedAfterThirtyMinutes_NotBefore()
    {
        var rig = Create();
        await rig.Tick();

        rig.Advance(WeatherPoller.ForecastRefresh - WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(1);

        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Forecast_RefreshedAfterTenKilometres_NotBefore()
    {
        var rig = Create();
        await rig.Tick();

        // 0.08 deg of latitude is ~8.9 km.
        rig.Client.Data.ApplyPosition(Lat + 0.08, Lon);
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(1);

        // 0.1 deg is ~11.1 km.
        rig.Client.Data.ApplyPosition(Lat + 0.1, Lon);
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(2);
        await Assert.That(rig.Store.OwnForecast!.Latitude).IsEqualTo(Lat + 0.1);
    }

    [Test]
    public async Task ForecastTransientFailure_KeepsTheLastForecast_AndBacksOffUpToThirtyMinutes()
    {
        var rig = Create();
        await rig.Tick();
        var held = rig.Store.OwnForecast;

        rig.Api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(503);
        rig.Advance(WeatherPoller.ForecastRefresh);
        var start = rig.Time.GetUtcNow();
        var attempts = new List<double>();
        int last = rig.Api.ForecastCalls.Count;
        for (int i = 0; i < TicksIn(TimeSpan.FromHours(3)); i++)
        {
            await rig.Tick();
            if (rig.Api.ForecastCalls.Count != last)
            {
                last = rig.Api.ForecastCalls.Count;
                attempts.Add((rig.Time.GetUtcNow() - start).TotalMinutes);
            }
            rig.Advance(WeatherPoller.CheckInterval);
        }

        // 0, +1, +2, +4, +8, +16, then every 30 min.
        await Assert.That(attempts.Take(8)).IsEquivalentTo(new[] { 0.0, 1, 3, 7, 15, 31, 61, 91 });
        await Assert.That(rig.Store.OwnForecast).IsSameReferenceAs(held);
        await Assert.That(rig.Store.LastFailure).IsEqualTo(WeatherFailure.Transient);
        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.Available);
    }

    [Test]
    public async Task ForecastProviderError_IsRetriedWithBackoff_NotGivenUp()
    {
        // open-meteo answers 400 "fetching / parsing weather data!" while
        // its upstream is unreachable; that clears once the boat is back
        // in range, so it must not park the forecast for hours.
        var rig = Create();
        rig.Api.Forecast = (_, _, _) =>
            FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "fetching / parsing weather data!");
        await rig.Tick();
        await Assert.That(rig.Store.LastFailure).IsEqualTo(WeatherFailure.ProviderError);
        await Assert.That(rig.Store.LastFailureMessage).IsEqualTo("fetching / parsing weather data!");

        rig.Api.Forecast = (_, _, _) =>
            OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherPoint>>.Ok([new WeatherPoint(TestClock.FixedUtcNow)]);
        rig.Advance(WeatherPoller.BackoffMin);
        await rig.Tick();

        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(2);
        await Assert.That(rig.Store.OwnForecast).IsNotNull();
        await Assert.That(rig.Store.LastFailure).IsNull();
    }

    [Test]
    public async Task ForecastNoProvider_DropsBackToProbing()
    {
        var rig = Create();
        await rig.Tick();
        rig.Api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "No providers registered!");

        rig.Advance(WeatherPoller.ForecastRefresh);
        await rig.Tick();

        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.NoProvider);
        await Assert.That(rig.Store.OwnForecast).IsNull();
        rig.Advance(WeatherPoller.ProbeRetryUnavailable);
        await rig.Tick();
        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(2);
    }

    [Test]
    public async Task ForecastAuthFailure_StopsRequests()
    {
        var rig = Create();
        rig.Api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(403);

        await rig.Tick();
        for (int i = 0; i < 100; i++)
        {
            rig.Advance(WeatherPoller.CheckInterval);
            await rig.Tick();
        }

        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(1);
        await Assert.That(rig.Store.LastFailure).IsEqualTo(WeatherFailure.Auth);
    }

    [Test]
    public async Task ConnectEdge_RetriesAForecastInBackoffAtOnce()
    {
        var rig = Create();
        rig.Api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(null, "connection refused");
        await rig.Tick();
        rig.Advance(WeatherPoller.BackoffMin);
        await rig.Tick();
        // Inside the two-minute backoff now.
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(2);

        rig.Client.Connect();
        await rig.Tick();

        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(3);
        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(2);
    }

    [Test]
    public async Task Cancellation_DropsTheLateAnswer()
    {
        var rig = Create();
        using var cts = new CancellationTokenSource();
        rig.Api.Providers = () =>
        {
            cts.Cancel();
            return FakeWeatherApi.OkProviders("OpenMeteo");
        };

        await rig.Poller.TickAsync(cts.Token);

        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.Unknown);
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(0);
    }

    // --- Loop -----------------------------------------------------------

    [Test]
    public async Task Loop_TicksOnTheInjectedClock_AndStopsOnStop()
    {
        var time = new TimerAwareFakeTimeProvider(TestClock.FixedUtcNow);
        var rig = Create(time: time);
        rig.Api.Providers = () => FakeWeatherApi.OkProviders();

        await rig.Poller.StartAsync(CancellationToken.None);
        // First tick runs at start, then the loop waits on its first timer.
        await time.AdvanceWhenArmedAsync(1, WeatherPoller.ProbeRetryUnavailable);
        await time.WaitForTimersCreatedAsync(2);
        await rig.Poller.StopAsync(CancellationToken.None);

        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(2);
        rig.Poller.Dispose();
    }

    [Test]
    public async Task Loop_AFaultingTick_DoesNotEndTheLoop()
    {
        var time = new TimerAwareFakeTimeProvider(TestClock.FixedUtcNow);
        var rig = Create(time: time);
        int calls = 0;
        rig.Api.Providers = () =>
        {
            if (++calls == 1) throw new InvalidOperationException("bug");
            return FakeWeatherApi.OkProviders("OpenMeteo");
        };

        await rig.Poller.StartAsync(CancellationToken.None);
        // The provider is still unknown after the fault, so the next tick
        // probes again.
        await time.AdvanceWhenArmedAsync(1, WeatherPoller.CheckInterval);
        await time.WaitForTimersCreatedAsync(2);
        await rig.Poller.StopAsync(CancellationToken.None);

        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.Available);
        rig.Poller.Dispose();
    }
}
