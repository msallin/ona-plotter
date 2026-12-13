using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins when the weather poller talks to the server: nothing beyond the
/// probe while no provider is installed, the re-probe cadence, the
/// own-position and warnings refresh triggers (age, distance), backoff on
/// failure, the auth stop, the WEATHER switch and the connect edge. Ticks are driven directly against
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
        FakeSettings Settings,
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
        var settings = new FakeSettings();
        var source = new PointForecastSource(api, new PointForecastCache(time), time);
        var route = new RouteForecastService(new Services.Resources.FakeRouteApi(), source, client, () => null,
            time, NullLogger<RouteForecastService>.Instance);
        var poller = new WeatherPoller(api, source, store, route, client, settings, time, NullLogger<WeatherPoller>.Instance);
        return new Rig(poller, api, store, client, settings, time);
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

    [Test]
    public async Task FailedReprobeWhileAvailable_RetriedWithBackoff_NotOnlyOnTheNextConnect()
    {
        var rig = Create();
        await rig.Tick();
        rig.Api.Providers = () => FakeWeatherApi.Fail<IReadOnlyList<WeatherProvider>>(503);
        rig.Client.Connect();
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Store.LastFailure).IsEqualTo(WeatherFailure.Transient);
        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.Available);

        // Retried after the 1 min backoff, without another connect.
        rig.Api.Providers = () => FakeWeatherApi.OkProviders("OpenMeteo");
        rig.Advance(WeatherPoller.BackoffMin - WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(2);
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(3);
        await Assert.That(rig.Store.LastFailure).IsNull();

        // Once it answered, an Available server is not probed on a timer.
        for (int i = 0; i < TicksIn(TimeSpan.FromMinutes(20)); i++)
        {
            rig.Advance(WeatherPoller.CheckInterval);
            await rig.Tick();
        }
        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(3);
    }

    [Test]
    public async Task OtherDefaultProviderAfterReconnect_ForecastAndWarningsRefetchedAtOnce()
    {
        var rig = Create();
        await rig.Tick();
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(1);

        // Same provider after a reconnect: the held data stays.
        rig.Client.Connect();
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(1);
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(1);

        // The helm switched the default to OpenWeather: nothing of
        // OpenMeteo's is kept, not even its cache entry.
        rig.Api.Providers = () => FakeWeatherApi.OkProviders("OpenWeather");
        rig.Client.Connect();
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();

        await Assert.That(rig.Store.ProviderName).IsEqualTo("OpenWeather");
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(2);
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(2);
        await Assert.That(rig.Store.OwnForecast!.FetchedUtc).IsEqualTo(rig.Time.GetUtcNow().UtcDateTime);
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

    // --- Warnings -------------------------------------------------------

    private static WeatherWarning Gale(string key = "k1") =>
        new(TestClock.FixedUtcNow, TestClock.FixedUtcNow.AddHours(6), "Gale", "SW 8", "MetService", key);

    [Test]
    public async Task Warnings_FetchedWithTheForecast_AndStored()
    {
        var rig = Create();
        rig.Api.Warnings = (_, _) => OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherWarning>>.Ok([Gale()]);

        await rig.Tick();

        await Assert.That(rig.Api.WarningCalls.Single()).IsEqualTo((Lat, Lon));
        await Assert.That(rig.Store.Warnings.Single().Key).IsEqualTo("k1");
        await Assert.That(rig.Store.WarningsFetchedUtc).IsEqualTo(TestClock.FixedUtcNow);
        await Assert.That(rig.Store.WarningsSupported).IsTrue();
    }

    [Test]
    public async Task Warnings_RefreshedEveryFifteenMinutes_AndAfterTenKilometres()
    {
        var rig = Create();
        await rig.Tick();

        rig.Advance(WeatherPoller.WarningsRefresh - WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(1);
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(2);

        rig.Client.Data.ApplyPosition(Lat + 0.1, Lon);
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(3);
        await Assert.That(rig.Api.WarningCalls[2]).IsEqualTo((Lat + 0.1, Lon));
    }

    [Test]
    public async Task Warnings_RuleSwitchedOff_NoWarningsRequest()
    {
        var rig = Create();
        await rig.Settings.SetAlarmRuleDisabledAsync("WEATHER", disabled: true);

        await rig.Tick();

        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(1);
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(0);

        await rig.Settings.SetAlarmRuleDisabledAsync("WEATHER", disabled: false);
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task OpenMeteoWarnings400_MarksUnsupported_RetriesAfterThirtyMinutes_WhileForecastsContinue()
    {
        var rig = Create();
        rig.Api.Warnings = (_, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherWarning>>(400, "open-meteo");

        await rig.Tick();
        await Assert.That(rig.Store.WarningsSupported).IsFalse();
        // The forecast is unaffected.
        await Assert.That(rig.Store.LastFailure).IsNull();

        for (int i = 0; i < TicksIn(WeatherPoller.WarningsNotImplementedRetry) - 1; i++)
        {
            rig.Advance(WeatherPoller.CheckInterval);
            await rig.Tick();
        }
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(1);
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(1);

        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(2);
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(400, "Error fetching weather warnings from provider!")]
    [Arguments(400, "fetching / parsing weather data!")]
    [Arguments(400, null)]
    public async Task WarningsProviderFailingUpstream_IsTransient_ListAndSupportStay(int status, string? message)
    {
        // openweather out of internet range: a 400, but not "no warnings".
        var rig = Create();
        rig.Api.Warnings = (_, _) => OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherWarning>>.Ok([Gale()]);
        await rig.Tick();

        rig.Api.Warnings = (_, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherWarning>>(status, message);
        rig.Advance(WeatherPoller.WarningsRefresh);
        await rig.Tick();
        rig.Advance(WeatherPoller.BackoffMin);
        await rig.Tick();

        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(3);
        await Assert.That(rig.Store.WarningsSupported).IsTrue();
        await Assert.That(rig.Store.Warnings.Single().Key).IsEqualTo("k1");
    }

    [Test]
    [Arguments("open-meteo", true)]
    [Arguments("Error fetching weather warnings from provider!", false)]
    [Arguments("Open-Meteo", false)]
    [Arguments(null, false)]
    public async Task IsWarningsNotImplemented_OnlyTheKnownShape(string? message, bool expected)
    {
        await Assert.That(WeatherPoller.IsWarningsNotImplemented(message)).IsEqualTo(expected);
    }

    [Test]
    public async Task ProviderSwapped_WarningsAskedAtOnce_NotAfterTheOldRetry()
    {
        var rig = Create();
        rig.Api.Warnings = (_, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherWarning>>(400, "open-meteo");
        await rig.Tick();

        // open-meteo is removed, openweather installed. The boat's next
        // forecast (after a 11 km move) answers "no provider"...
        rig.Api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "No providers registered!");
        rig.Client.Data.ApplyPosition(Lat + 0.1, Lon);
        rig.Advance(TimeSpan.FromMinutes(5));
        await rig.Tick();
        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.NoProvider);

        // ...and the re-probe 10 min later finds the new provider.
        rig.Api.Forecast = (_, _, _) =>
            OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherPoint>>.Ok([new WeatherPoint(TestClock.FixedUtcNow)]);
        rig.Api.Warnings = (_, _) => OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherWarning>>.Ok([Gale()]);
        rig.Advance(WeatherPoller.ProbeRetryUnavailable);
        await rig.Tick();

        // 15 min after the open-meteo 400, inside its 30 min retry.
        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.Available);
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(2);
        await Assert.That(rig.Store.Warnings.Single().Key).IsEqualTo("k1");
    }

    [Test]
    public async Task WarningsTransientFailure_BacksOff_AndKeepsTheHeldList()
    {
        var rig = Create();
        rig.Api.Warnings = (_, _) => OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherWarning>>.Ok([Gale()]);
        await rig.Tick();

        rig.Api.Warnings = (_, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherWarning>>(504);
        rig.Advance(WeatherPoller.WarningsRefresh);
        await rig.Tick();
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(2);
        rig.Advance(WeatherPoller.BackoffMin - WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(3);

        await Assert.That(rig.Store.Warnings.Count).IsEqualTo(1);
        await Assert.That(rig.Store.WarningsFetchedUtc).IsEqualTo(TestClock.FixedUtcNow);
        // A warnings failure is not a forecast failure.
        await Assert.That(rig.Store.LastFailure).IsNull();
    }

    // --- Route forecast -------------------------------------------------

    [Test]
    public async Task ActiveRoute_TheRouteForecastGetsItsTurn()
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var api = new FakeWeatherApi();
        var store = new WeatherForecastStore();
        var client = new FakeSignalkClient();
        client.Data.ApplyPosition(Lat, Lon);
        client.Data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r1");
        client.Data.Apply("navigation.course.activeRoute.pointIndex", 0);
        var routes = new RouteForecastServiceTests.CoordsRouteApi();
        routes.ByHref["/resources/routes/r1"] = [[Lat + 0.1, Lon], [Lat + 0.2, Lon]];
        var source = new PointForecastSource(api, new PointForecastCache(time), time);
        var route = new RouteForecastService(routes, source, client, () => 3.0, time, NullLogger<RouteForecastService>.Instance);
        var poller = new WeatherPoller(api, source, store, route, client, new FakeSettings(), time, NullLogger<WeatherPoller>.Instance);

        await poller.TickAsync(CancellationToken.None);
        await Assert.That(route.Legs.Count).IsEqualTo(2);

        // The provider goes away: the route forecast goes with it.
        api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "No providers registered!");
        time.Advance(WeatherPoller.ForecastRefresh);
        await poller.TickAsync(CancellationToken.None);
        time.Advance(WeatherPoller.CheckInterval);
        await poller.TickAsync(CancellationToken.None);
        await Assert.That(route.Legs.Count).IsEqualTo(0);
    }

    private static (WeatherPoller Poller, FakeWeatherApi Api, RouteForecastServiceTests.CoordsRouteApi Routes, FakeTimeProvider Time)
        RouteRig()
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var api = new FakeWeatherApi();
        var client = new FakeSignalkClient();
        client.Data.ApplyPosition(Lat, Lon);
        client.Data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r1");
        client.Data.Apply("navigation.course.activeRoute.pointIndex", 0);
        var routes = new RouteForecastServiceTests.CoordsRouteApi();
        routes.ByHref["/resources/routes/r1"] = [[Lat + 0.1, Lon], [Lat + 0.2, Lon]];
        var source = new PointForecastSource(api, new PointForecastCache(time), time);
        var route = new RouteForecastService(routes, source, client, () => 3.0, time, NullLogger<RouteForecastService>.Instance);
        var poller = new WeatherPoller(api, source, new WeatherForecastStore(), route, client, new FakeSettings(), time,
            NullLogger<WeatherPoller>.Instance);
        return (poller, api, routes, time);
    }

    [Test]
    public async Task OwnForecastBackingOff_NoRouteRequests()
    {
        var (poller, api, routes, time) = RouteRig();
        api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(null, "connection refused");

        for (int i = 0; i < TicksIn(TimeSpan.FromMinutes(10)); i++)
        {
            await poller.TickAsync(CancellationToken.None);
            time.Advance(WeatherPoller.CheckInterval);
        }

        // Only the own-position attempts (backoff 1, 2, 4 min): no waypoint ones.
        await Assert.That(api.ForecastCalls.All(c => c.Lat == Lat)).IsTrue();
        await Assert.That(routes.Fetches).IsEqualTo(0);
    }

    [Test]
    public async Task Auth401_NoRouteRequests()
    {
        var (poller, api, routes, time) = RouteRig();
        api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(401);

        for (int i = 0; i < 30; i++)
        {
            await poller.TickAsync(CancellationToken.None);
            time.Advance(WeatherPoller.CheckInterval);
        }

        await Assert.That(api.ForecastCalls.Count).IsEqualTo(1);
        await Assert.That(routes.Fetches).IsEqualTo(0);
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
