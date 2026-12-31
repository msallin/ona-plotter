using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Weather;
using OnaPlotter.Utilities;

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
        FakeTimeProvider Time,
        SwitchableServer Server)
    {
        public Task Tick() => Poller.TickAsync(CancellationToken.None);
        public void Advance(TimeSpan by) => Time.Advance(by);
    }

    private static int TicksIn(TimeSpan span) => (int)(span / WeatherPoller.CheckInterval);

    /// <summary>The server the app talks to; Settings can point it at another.</summary>
    private sealed class SwitchableServer : OnaPlotter.Services.Api.ISignalKBaseUrl
    {
        public string BaseUrl { get; set; } = "http://boat.local:3000";
        public event Action? OnBaseUrlChanged { add { } remove { } }
        public Uri StreamUri() => new(BaseUrl.Replace("http", "ws") + "/signalk/v1/stream");
        public string Combine(string path) => BaseUrl + path;
    }

    private static Rig Create(bool withPosition = true, FakeTimeProvider? time = null,
        ILogger<WeatherPoller>? logger = null)
    {
        time ??= new FakeTimeProvider(TestClock.FixedUtcNow);
        var api = new FakeWeatherApi();
        var store = new WeatherForecastStore();
        var client = new FakeSignalkClient();
        if (withPosition) client.Data.ApplyPosition(Lat, Lon);
        var settings = new FakeSettings();
        var source = new PointForecastSource(api, new PointForecastCache(time), time);
        var route = new RouteForecastService(new FakeRouteApi(), source, client, new FakeUnitPreferences(), () => null,
            time, NullLogger<RouteForecastService>.Instance);
        var server = new SwitchableServer();
        var poller = new WeatherPoller(api, source, store, route, client, server, settings, time,
            logger ?? NullLogger<WeatherPoller>.Instance);
        return new Rig(poller, api, store, client, settings, time, server);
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
            [new WeatherProvider("OpenWeather", false), new WeatherProvider("OpenMeteo", true)]);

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
        // The held provider and its forecast stay good: a failed check of
        // the provider list is no forecast failure.
        await Assert.That(rig.Store.LastFailure).IsNull();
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
    public async Task ProbeBackoff_StartsOverAfterAnAnswer()
    {
        var rig = Create();
        rig.Api.Providers = () => FakeWeatherApi.Fail<IReadOnlyList<WeatherProvider>>(503);
        await rig.Tick();
        rig.Api.Providers = () => FakeWeatherApi.OkProviders();
        rig.Advance(WeatherPoller.BackoffMin);
        await rig.Tick();
        rig.Api.Providers = () => FakeWeatherApi.Fail<IReadOnlyList<WeatherProvider>>(503);
        rig.Advance(WeatherPoller.ProbeRetryUnavailable);
        await rig.Tick();
        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(3);

        rig.Advance(WeatherPoller.BackoffMin);
        await rig.Tick();

        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(4);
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

        await Assert.That(rig.Api.ForecastCalls.Single()).IsEqualTo((Lat, Lon, PointForecastSource.MinCount));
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

        rig.Advance(PointForecastSource.MaxAge - WeatherPoller.CheckInterval);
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
        rig.Advance(PointForecastSource.MaxAge);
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

        rig.Advance(PointForecastSource.MaxAge);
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

    [Test]
    [Arguments("forecast")]
    [Arguments("warnings")]
    public async Task Cancellation_DropsALateDataAnswer(string late)
    {
        var rig = Create();
        using var cts = new CancellationTokenSource();
        var forecast = rig.Api.Forecast;
        rig.Api.Forecast = (lat, lon, count) =>
        {
            if (late == "forecast") cts.Cancel();
            return forecast(lat, lon, count);
        };
        rig.Api.Warnings = (_, _) =>
        {
            cts.Cancel();
            return ApiResult<IReadOnlyList<WeatherWarning>>.Ok([Gale()]);
        };

        await rig.Poller.TickAsync(cts.Token);

        await Assert.That(rig.Store.OwnForecast is null).IsEqualTo(late == "forecast");
        await Assert.That(rig.Store.WarningsFetchedUtc).IsNull();
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(late == "forecast" ? 0 : 1);
    }

    [Test]
    public async Task NoDefaultProvider_TheFirstOneCounts()
    {
        var rig = Create();
        rig.Api.Providers = () => ApiResult<IReadOnlyList<WeatherProvider>>.Ok(
            [new WeatherProvider("OpenWeather", false), new WeatherProvider("OpenMeteo", false)]);

        await rig.Tick();

        await Assert.That(rig.Store.ProviderName).IsEqualTo("OpenWeather");
    }

    [Test]
    public async Task WarningsAuthFailure_StopsRequests()
    {
        var rig = Create();
        rig.Api.Warnings = (_, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherWarning>>(401, "Unauthorized");

        await rig.Tick();
        rig.Advance(WeatherPoller.BackoffMax);
        await rig.Tick();

        await Assert.That((rig.Api.ProviderCalls, rig.Api.ForecastCalls.Count, rig.Api.WarningCalls.Count)).IsEqualTo((1, 1, 1));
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

    private static Rig CreateOpenMeteo()
    {
        var rig = Create();
        rig.Api.Warnings = (_, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherWarning>>(400, "open-meteo");
        return rig;
    }

    /// <summary>Ticks every <see cref="WeatherPoller.CheckInterval"/> for <paramref name="span"/>.</summary>
    private static async Task RunFor(Rig rig, TimeSpan span)
    {
        for (int i = 0; i < TicksIn(span); i++)
        {
            rig.Advance(WeatherPoller.CheckInterval);
            await rig.Tick();
        }
    }

    [Test]
    public async Task OpenMeteoWarnings400_MarksUnsupported_NeverAskedAgain_WhileForecastsContinue()
    {
        // A day at anchor with open-meteo: one warnings request, ever.
        var rig = CreateOpenMeteo();

        await rig.Tick();
        await Assert.That(rig.Store.WarningsSupported).IsFalse();
        // The forecast is unaffected.
        await Assert.That(rig.Store.LastFailure).IsNull();

        await RunFor(rig, TimeSpan.FromHours(6));

        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(1);
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(13);
        await Assert.That(rig.Store.WarningsSupported).IsFalse();
        // Only the provider list, a quarter-hourly 200, watches for a switch.
        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(1 + 24);
    }

    [Test]
    public async Task OpenMeteoWarnings400_DefaultSwitchedWhileConnected_AskedWithinTheRefresh()
    {
        // The helm makes OpenWeather the default in the server admin; the
        // server swaps providers on the fly and the socket stays up.
        var rig = CreateOpenMeteo();
        await rig.Tick();

        rig.Api.Providers = () => FakeWeatherApi.OkProviders("OpenWeather");
        rig.Api.Warnings = (_, _) => OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherWarning>>.Ok([Gale()]);
        await RunFor(rig, WeatherPoller.WarningsRefresh - WeatherPoller.CheckInterval);
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(1);

        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();

        await Assert.That(rig.Store.ProviderName).IsEqualTo("OpenWeather");
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(2);
        await Assert.That(rig.Store.Warnings.Single().Key).IsEqualTo("k1");
    }

    [Test]
    public async Task WarningsSupported_NoExtraProbes()
    {
        // A provider with warnings is probed on connect only, as before.
        var rig = Create();
        await rig.Tick();

        await RunFor(rig, TimeSpan.FromHours(2));

        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(1);
    }

    [Test]
    public async Task OpenMeteoWarnings400_MovingTheBoat_DoesNotAskAgain()
    {
        var rig = CreateOpenMeteo();
        await rig.Tick();

        rig.Client.Data.ApplyPosition(Lat + 0.5, Lon);
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();

        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(2);
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task OpenMeteoWarnings400_ReconnectsToTheSameProvider_DoNotAskAgain()
    {
        // Flaky boat wifi: the socket drops and comes back every few
        // minutes, each time the probe finds the same OpenMeteo.
        var rig = CreateOpenMeteo();
        await rig.Tick();

        for (int i = 0; i < 5; i++)
        {
            rig.Client.Disconnect();
            rig.Client.Connect();
            await RunFor(rig, TimeSpan.FromMinutes(20));
        }

        // Every reconnect probed (plus the quarter-hourly look), each
        // finding the same OpenMeteo.
        await Assert.That(rig.Api.ProviderCalls).IsGreaterThanOrEqualTo(6);
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(1);
        await Assert.That(rig.Store.WarningsSupported).IsFalse();
    }

    [Test]
    public async Task OpenMeteoWarnings400_AnotherDefaultProvider_AskedAtOnce()
    {
        var rig = CreateOpenMeteo();
        await rig.Tick();
        await RunFor(rig, TimeSpan.FromMinutes(5));

        // The helm made OpenWeather the default; the server restarted.
        rig.Api.Providers = () => FakeWeatherApi.OkProviders("OpenWeather");
        rig.Api.Warnings = (_, _) => OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherWarning>>.Ok([Gale()]);
        rig.Client.Connect();
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();

        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(2);
        await Assert.That(rig.Store.WarningsSupported).IsTrue();
        await Assert.That(rig.Store.Warnings.Single().Key).IsEqualTo("k1");
    }

    [Test]
    public async Task OpenMeteoWarnings400_ProviderGoneAndBack_AskedAgain()
    {
        var rig = CreateOpenMeteo();
        await rig.Tick();

        // The plugin was disabled and re-enabled while the socket was down.
        rig.Api.Providers = () => FakeWeatherApi.OkProviders();
        rig.Client.Connect();
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();
        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.NoProvider);

        rig.Api.Providers = () => FakeWeatherApi.OkProviders("OpenMeteo");
        rig.Advance(WeatherPoller.ProbeRetryUnavailable);
        await rig.Tick();

        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(2);
        await Assert.That(rig.Store.WarningsSupported).IsFalse();
    }

    [Test]
    public async Task OpenMeteoWarnings400_AnotherServerWithTheSameProviderName_AskedAgain()
    {
        // The helm points the app at the other boat's server, which runs
        // an "OpenMeteo" too, but it might be another plugin by that name.
        var rig = CreateOpenMeteo();
        await rig.Tick();

        rig.Server.BaseUrl = "http://other-boat.local:3000";
        rig.Api.Warnings = (_, _) => OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherWarning>>.Ok([]);
        rig.Client.Connect();
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();

        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(2);
        await Assert.That(rig.Store.WarningsSupported).IsTrue();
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
    public async Task ProviderSwappedWhileUnsupported_WarningsAskedAsSoonAsTheNewOneIsFound()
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

        await Assert.That(rig.Store.Availability).IsEqualTo(WeatherAvailability.Available);
        await Assert.That(rig.Api.WarningCalls.Count).IsEqualTo(2);
        await Assert.That(rig.Store.Warnings.Single().Key).IsEqualTo("k1");
    }

    [Test]
    [Arguments("OpenWeather", null, true)] // another provider after a time without one
    [Arguments("OpenMeteo", null, false)] // the same one is back
    [Arguments("OpenMeteo", "http://other-boat.local:3000", true)] // of the same name on another server
    public async Task ProviderBackAfterItWasGone_ForgetsTheForecastsOfAnotherOne(string name, string? server, bool forgets)
    {
        var rig = Create();
        await rig.Tick();
        rig.Api.Providers = () => FakeWeatherApi.OkProviders();
        rig.Client.Connect();
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();

        rig.Api.Providers = () => FakeWeatherApi.OkProviders(name);
        if (server is not null) rig.Server.BaseUrl = server;
        rig.Advance(WeatherPoller.ProbeRetryUnavailable);
        await rig.Tick();

        // The forecast is not half an hour old, so the same provider's still serves.
        await Assert.That(rig.Api.ForecastCalls.Count).IsEqualTo(forgets ? 2 : 1);
        await Assert.That(rig.Store.OwnForecast).IsNotNull();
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

    // --- What a success or a reconnect forgets --------------------------

    // 10 km north of (0, 8), to the last bit.
    private const double TenKilometres = 0.08993216059187305;

    [Test]
    public async Task ABoatExactlyTenKilometresOn_HasMovedFarEnough()
    {
        var rig = Create(withPosition: false);
        rig.Client.Data.ApplyPosition(0, Lon);
        await rig.Tick();
        await Assert.That(GeoMath.HaversineMeters(0, Lon, TenKilometres, Lon)).IsEqualTo(WeatherPoller.MoveRefetchMeters);

        rig.Client.Data.ApplyPosition(TenKilometres, Lon);
        rig.Advance(WeatherPoller.CheckInterval);
        await rig.Tick();

        await Assert.That((rig.Api.ForecastCalls.Count, rig.Api.WarningCalls.Count)).IsEqualTo((2, 2));
    }

    private static async Task<int> CallsAfter(Rig rig, TimeSpan span, Func<int> calls)
    {
        rig.Advance(span);
        await rig.Tick();
        return calls();
    }

    [Test]
    [Arguments(true)]  // the next forecast after an answer
    [Arguments(false)] // and after a reconnect
    public async Task TheForecastsBackoff_StartsAgain(bool answered)
    {
        var rig = Create();
        var good = rig.Api.Forecast;
        rig.Api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(504);
        await rig.Tick();
        await CallsAfter(rig, WeatherPoller.BackoffMin, () => 0);
        if (answered)
        {
            rig.Api.Forecast = good;
            await CallsAfter(rig, 2 * WeatherPoller.BackoffMin, () => 0);
            rig.Api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(504);
            rig.Advance(PointForecastSource.MaxAge);
        }
        else rig.Client.Connect();
        await rig.Tick();
        int failed = rig.Api.ForecastCalls.Count;

        await Assert.That(await CallsAfter(rig, WeatherPoller.BackoffMin, () => rig.Api.ForecastCalls.Count)).IsEqualTo(failed + 1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TheWarningsBackoff_StartsAgain(bool answered)
    {
        var rig = Create();
        var good = rig.Api.Warnings;
        ApiResult<IReadOnlyList<WeatherWarning>> Fails(double lat, double lon) =>
            FakeWeatherApi.Fail<IReadOnlyList<WeatherWarning>>(504);
        rig.Api.Warnings = Fails;
        await rig.Tick();
        await CallsAfter(rig, WeatherPoller.BackoffMin, () => 0);
        if (answered)
        {
            rig.Api.Warnings = good;
            await CallsAfter(rig, 2 * WeatherPoller.BackoffMin, () => 0);
            rig.Api.Warnings = Fails;
            rig.Advance(WeatherPoller.WarningsRefresh);
        }
        else rig.Client.Connect();
        await rig.Tick();
        int failed = rig.Api.WarningCalls.Count;

        await Assert.That(await CallsAfter(rig, WeatherPoller.BackoffMin, () => rig.Api.WarningCalls.Count)).IsEqualTo(failed + 1);
    }

    [Test]
    public async Task TheProbesBackoff_StartsAgain_AfterAReconnect()
    {
        var rig = Create();
        rig.Api.Providers = () => FakeWeatherApi.Fail<IReadOnlyList<WeatherProvider>>(504);
        await rig.Tick();
        await CallsAfter(rig, WeatherPoller.BackoffMin, () => 0);
        rig.Client.Connect();
        await rig.Tick();
        int failed = rig.Api.ProviderCalls;

        await Assert.That(await CallsAfter(rig, WeatherPoller.BackoffMin, () => rig.Api.ProviderCalls)).IsEqualTo(failed + 1);
    }

    [Test]
    public async Task OfTwoDefaultProviders_TheFirstCounts()
    {
        var rig = Create();
        rig.Api.Providers = () => ApiResult<IReadOnlyList<WeatherProvider>>.Ok(
            [new WeatherProvider("OpenWeather", true), new WeatherProvider("OpenMeteo", true)]);

        await rig.Tick();

        await Assert.That(rig.Store.ProviderName).IsEqualTo("OpenWeather");
    }

    [Test]
    [Arguments("OpenMeteo", 0)]   // the same one: its failing forecast still waits
    [Arguments("OpenWeather", 1)] // another: asked at once
    public async Task ALookForAnotherProvider_RetriesAtOnceOnlyForANewOne(string found, int asked)
    {
        var rig = CreateOpenMeteo();
        await rig.Tick();
        rig.Api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(504);
        rig.Client.Data.ApplyPosition(Lat + 0.2, Lon);
        // Fails at 9, 10 and 12 minutes: the next try is at 16.
        foreach (int minutes in new[] { 9, 1, 2 }) await CallsAfter(rig, TimeSpan.FromMinutes(minutes), () => 0);
        rig.Api.Providers = () => FakeWeatherApi.OkProviders(found);
        // The look for another provider is due at 15 minutes.
        int before = rig.Api.ForecastCalls.Count;

        int after = await CallsAfter(rig, TimeSpan.FromMinutes(3), () => rig.Api.ForecastCalls.Count);

        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(2);
        await Assert.That(after - before).IsEqualTo(asked);
    }

    [Test]
    [Arguments(400, "No providers registered!")]
    [Arguments(404, "Not Found")]
    public async Task AFetchThatFindsNoProvider_IsNoFailureToShow(int status, string error)
    {
        var rig = Create();
        rig.Api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(status, error);

        await rig.Tick();

        await Assert.That(rig.Store.LastFailure).IsNull();
    }

    [Test]
    [Arguments(400, "No providers registered!")]
    [Arguments(404, "Not Found")]
    public async Task AProbeThatFindsNoProvider_WaitsTenMinutes(int status, string error)
    {
        var rig = Create();
        rig.Api.Providers = () => FakeWeatherApi.Fail<IReadOnlyList<WeatherProvider>>(status, error);
        await rig.Tick();

        await Assert.That(await CallsAfter(rig, WeatherPoller.ProbeRetryUnavailable - WeatherPoller.CheckInterval,
            () => rig.Api.ProviderCalls)).IsEqualTo(1);
    }

    [Test]
    public async Task ADisposedPoller_TicksNoMore()
    {
        var time = new TimerAwareFakeTimeProvider(TestClock.FixedUtcNow);
        var rig = Create(time: time);
        rig.Api.Providers = () => FakeWeatherApi.OkProviders();
        await rig.Poller.StartAsync(CancellationToken.None);
        await time.WaitForTimersCreatedAsync(1);

        rig.Poller.Dispose();
        time.Advance(WeatherPoller.ProbeRetryUnavailable);

        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(1);
    }

    // --- Route forecast -------------------------------------------------

    [Test]
    public async Task AnotherDefaultProvider_TheRouteIsForecastAnewAtOnce()
    {
        var (poller, api, _, route, _, client, time) = RouteRig();
        await poller.TickAsync(CancellationToken.None);
        api.Providers = () => FakeWeatherApi.OkProviders("OpenWeather");
        api.Forecast = (_, _, _) => ApiResult<IReadOnlyList<WeatherPoint>>.Ok(
            [.. Enumerable.Range(0, 48).Select(h => new WeatherPoint(TestClock.FixedUtcNow.AddHours(h), WindSpeedMs: 20))]);
        client.Connect();
        time.Advance(WeatherPoller.CheckInterval);

        await poller.TickAsync(CancellationToken.None);

        await Assert.That(route.Legs.All(l => l.Point!.WindSpeedMs == 20)).IsTrue();
    }

    [Test]
    public async Task ActiveRoute_TheRouteForecastGetsItsTurn()
    {
        var (poller, api, _, route, _, _, time) = RouteRig();

        await poller.TickAsync(CancellationToken.None);
        await Assert.That(route.Legs.Count).IsEqualTo(2);

        // The provider goes away: the route forecast goes with it.
        api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "No providers registered!");
        time.Advance(PointForecastSource.MaxAge);
        await poller.TickAsync(CancellationToken.None);
        time.Advance(WeatherPoller.CheckInterval);
        await poller.TickAsync(CancellationToken.None);
        await Assert.That(route.Legs.Count).IsEqualTo(0);
    }

    private static (WeatherPoller Poller, FakeWeatherApi Api, WeatherForecastStore Store, RouteForecastService Route,
        FakeRouteApi Routes, FakeSignalkClient Client, FakeTimeProvider Time)
        RouteRig()
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var api = new FakeWeatherApi();
        var store = new WeatherForecastStore();
        var client = new FakeSignalkClient();
        client.Data.ApplyPosition(Lat, Lon);
        client.Data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r1");
        client.Data.Apply("navigation.course.activeRoute.pointIndex", 0);
        var routes = new FakeRouteApi();
        routes.CoordsByHref["/resources/routes/r1"] = [[Lat + 0.1, Lon], [Lat + 0.2, Lon]];
        routes.CoordsByHref["/resources/routes/r2"] = [[Lat + 0.5, Lon], [Lat + 0.6, Lon]];
        var source = new PointForecastSource(api, new PointForecastCache(time), time);
        var route = new RouteForecastService(routes, source, client, new FakeUnitPreferences(), () => 3.0, time, NullLogger<RouteForecastService>.Instance);
        var poller = new WeatherPoller(api, source, store, route, client, new SwitchableServer(), new FakeSettings(), time,
            NullLogger<WeatherPoller>.Instance);
        return (poller, api, store, route, routes, client, time);
    }

    [Test]
    public async Task OutageOnARoute_TheLegsAndEtasGoOn_WithTheForecastsHeld()
    {
        var (poller, api, _, route, routes, client, time) = RouteRig();
        double[][] waypoints = [.. Enumerable.Range(1, 5).Select(i => new[] { Lat + 0.1 * i, Lon })];
        routes.CoordsByHref["/resources/routes/r1"] = waypoints;
        var start = TestClock.FixedUtcNow;
        api.Forecast = (_, _, _) => OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherPoint>>.Ok(
            [.. Enumerable.Range(0, 48).Select(h => new WeatherPoint(start.AddHours(h), WindSpeedMs: h))]);
        await poller.TickAsync(CancellationToken.None);
        await Assert.That(route.Legs.Select(l => l.Index)).IsEquivalentTo(new[] { 0, 1, 2, 3, 4 });
        await Assert.That(route.OfflineSinceFetchUtc).IsNull();

        // The internet is gone for two hours; the boat is 0.02 deg short of
        // the third waypoint by then.
        api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "fetching / parsing weather data!");
        for (int minute = 1; minute <= 120; minute++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            client.Data.ApplyPosition(Lat + 0.28 * minute / 120, Lon);
            client.Data.Apply("navigation.course.activeRoute.pointIndex", minute / 50);
            await poller.TickAsync(CancellationToken.None);
        }

        await Assert.That(route.Legs.Select(l => l.Index)).IsEquivalentTo(new[] { 2, 3, 4 });
        // 2.2 km at 3 m/s, then 11.1 km a leg.
        await Assert.That((route.Legs[0].EtaUtc!.Value - start).TotalHours).IsEqualTo(2.2).Within(0.05);
        await Assert.That((route.Legs[2].EtaUtc!.Value - start).TotalHours).IsEqualTo(4.26).Within(0.05);
        await Assert.That(route.Legs.Select(l => l.Point!.WindSpeedMs)).IsEquivalentTo(new double?[] { 2, 3, 4 });
        await Assert.That(route.OfflineSinceFetchUtc).IsEqualTo(start);
        await Assert.That(api.ForecastCalls.Count(c => waypoints.Any(w => w[0] == c.Lat))).IsEqualTo(waypoints.Length);

        // Back online: the next plan asks for what is old.
        api.Forecast = (_, _, _) => OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherPoint>>.Ok(
            [.. Enumerable.Range(0, 48).Select(h => new WeatherPoint(start.AddHours(h), WindSpeedMs: 20))]);
        time.Advance(WeatherPoller.BackoffMax);
        await poller.TickAsync(CancellationToken.None);
        await Assert.That(route.Legs.All(l => l.Point!.WindSpeedMs == 20)).IsTrue();
        await Assert.That(route.OfflineSinceFetchUtc).IsNull();
    }

    [Test]
    public async Task LoginWanted_DropsTheRouteForecast()
    {
        var (poller, api, _, route, _, _, time) = RouteRig();
        await poller.TickAsync(CancellationToken.None);

        api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(401);
        time.Advance(PointForecastSource.MaxAge);
        await poller.TickAsync(CancellationToken.None);

        // Nothing would plan it again until the login: no leg stands still.
        await Assert.That(route.Legs).IsEmpty();
    }

    [Test]
    public async Task ProviderWatchProbeFails_RouteForecastCarriesOn_ProbeRetried()
    {
        // Open-meteo parks the warnings, so the provider list is re-read
        // every 15 min. One of those reads hits a 503 while the boat's
        // forecast is fresh; the helm then edits the active route.
        var (poller, api, store, route, routes, _, time) = RouteRig();
        api.Warnings = (_, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherWarning>>(400, "open-meteo");
        async Task TickAfter(TimeSpan span)
        {
            time.Advance(span);
            await poller.TickAsync(CancellationToken.None);
        }

        await poller.TickAsync(CancellationToken.None);
        await Assert.That(store.WarningsSupported).IsFalse();
        await Assert.That(routes.GeometryCount).IsEqualTo(1);

        api.Providers = () => FakeWeatherApi.Fail<IReadOnlyList<WeatherProvider>>(503);
        await TickAfter(WeatherPoller.WarningsRefresh);
        await Assert.That(api.ProviderCalls).IsEqualTo(2);
        // The held forecast is still good: nothing reads as failed.
        await Assert.That(store.LastFailure).IsNull();
        await Assert.That(store.Availability).IsEqualTo(WeatherAvailability.Available);

        routes.CoordsByHref["/resources/routes/r1"] = [[Lat + 0.1, Lon + 0.1], [Lat + 0.2, Lon]];
        route.RouteChanged("r1");
        await TickAfter(WeatherPoller.CheckInterval);
        await Assert.That(routes.GeometryCount).IsEqualTo(2);
        await Assert.That(route.Legs.Count).IsEqualTo(2);

        // The provider check is retried on its own backoff, not in 15 min.
        api.Providers = () => FakeWeatherApi.OkProviders("OpenMeteo");
        await TickAfter(WeatherPoller.BackoffMin - WeatherPoller.CheckInterval);
        await Assert.That(api.ProviderCalls).IsEqualTo(3);
        await Assert.That(store.LastFailure).IsNull();
    }

    [Test]
    public async Task OwnForecastBackingOff_NoWaypointForecasts_TheRouteIsReadOnce()
    {
        var (poller, api, _, route, routes, _, time) = RouteRig();
        api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(null, "connection refused");

        for (int i = 0; i < TicksIn(TimeSpan.FromMinutes(10)); i++)
        {
            await poller.TickAsync(CancellationToken.None);
            time.Advance(WeatherPoller.CheckInterval);
        }

        // Only the own-position attempts (backoff 1, 2, 4 min): no waypoint ones.
        await Assert.That(api.ForecastCalls.All(c => c.Lat == Lat)).IsTrue();
        await Assert.That(routes.GeometryCount).IsEqualTo(1);
        await Assert.That(route.Legs.Count).IsEqualTo(2);
        await Assert.That(route.Legs.All(l => l.EtaUtc is not null && l.Label.EndsWith("no forecast"))).IsTrue();
        await Assert.That(route.OfflineSinceFetchUtc).IsNull();
    }

    [Test]
    public async Task BackNearTheHeldForecast_AfterAFailureElsewhere_TheWeatherIsNoLongerFailed()
    {
        var (poller, api, store, route, _, client, time) = RouteRig();
        await poller.TickAsync(CancellationToken.None);
        var answer = api.Forecast;
        api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(503);
        time.Advance(WeatherPoller.CheckInterval);
        client.Data.ApplyPosition(Lat - 0.1, Lon);
        await poller.TickAsync(CancellationToken.None);
        await Assert.That(store.LastFailure).IsEqualTo(WeatherFailure.Transient);

        api.Forecast = answer;
        client.Data.ApplyPosition(Lat, Lon);
        time.Advance(WeatherPoller.BackoffMin - WeatherPoller.CheckInterval);
        await poller.TickAsync(CancellationToken.None);
        await Assert.That(store.LastFailure).IsEqualTo(WeatherFailure.Transient).Because("the retry waits its time");

        client.Data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r2");
        client.Data.Apply("navigation.course.activeRoute.pointIndex", 0);
        time.Advance(WeatherPoller.CheckInterval);
        await poller.TickAsync(CancellationToken.None);

        await Assert.That(store.LastFailure).IsNull();
        await Assert.That(route.Legs.Count).IsEqualTo(2);
        await Assert.That(api.ForecastCalls.Any(c => c.Lat == Lat + 0.5)).IsTrue().Because("the route may fetch again");
    }

    [Test]
    public async Task OutageWithOpenMeteo_TheProviderListStillAnswers_TheForecastStaysFailed()
    {
        // Without warnings the provider list is re-read every 15 min, and
        // the boat's own server answers that without the internet.
        var (poller, api, store, route, _, _, time) = RouteRig();
        api.Warnings = (_, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherWarning>>(400, "open-meteo");
        await poller.TickAsync(CancellationToken.None);
        int waypointCalls = api.ForecastCalls.Count(c => c.Lat != Lat);
        await Assert.That(waypointCalls).IsEqualTo(route.Legs.Count);
        int probes = api.ProviderCalls;

        api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "fetching / parsing weather data!");
        time.Advance(PointForecastSource.MaxAge);
        int ticksNotFailed = 0;
        for (int i = 0; i < TicksIn(TimeSpan.FromHours(2)); i++)
        {
            await poller.TickAsync(CancellationToken.None);
            if (store.LastFailure != WeatherFailure.ProviderError) ticksNotFailed++;
            time.Advance(WeatherPoller.CheckInterval);
        }

        await Assert.That(api.ProviderCalls).IsGreaterThan(probes + 4);
        await Assert.That(ticksNotFailed).IsEqualTo(0);
        await Assert.That(api.ForecastCalls.Count(c => c.Lat != Lat)).IsEqualTo(waypointCalls);
    }

    [Test]
    public async Task Auth401_NoRouteRequests()
    {
        var (poller, api, _, _, routes, _, time) = RouteRig();
        api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(401);

        for (int i = 0; i < 30; i++)
        {
            await poller.TickAsync(CancellationToken.None);
            time.Advance(WeatherPoller.CheckInterval);
        }

        await Assert.That(api.ForecastCalls.Count).IsEqualTo(1);
        await Assert.That(routes.GeometryCount).IsEqualTo(0);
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
    public async Task Loop_AStopDuringARequest_IsNoFault()
    {
        var logger = new RecordingLogger<WeatherPoller>();
        var rig = Create(logger: logger);
        using var cts = new CancellationTokenSource();
        rig.Api.Providers = () =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };

        await rig.Poller.RunAsync(cts.Token);
        // And a loop that is stopped before it starts asks nothing.
        await rig.Poller.RunAsync(cts.Token);

        await Assert.That(rig.Api.ProviderCalls).IsEqualTo(1);
        await Assert.That(logger.Entries).IsEmpty();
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
