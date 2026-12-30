using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Weather;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Weather;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the "Forecast here" sheet: the tapped position as its title, the
/// coming day 3-hourly from the shared forecast source, the provider's
/// message on failure, and the Legend's dismissal contract.
/// </summary>
public class WeatherHereSheetTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    private static (BunitContext Ctx, FakeWeatherApi Api) Context()
    {
        var ctx = new BunitContext();
        var time = new FakeTimeProvider(Now);
        time.SetLocalTimeZone(TimeZoneInfo.Utc);
        var api = new FakeWeatherApi
        {
            Forecast = (_, _, _) => OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherPoint>>.Ok(
                Enumerable.Range(0, 36).Select(h => new WeatherPoint(Now.AddHours(h), WindSpeedMs: 7.2)).ToList()),
        };
        var store = new WeatherForecastStore();
        store.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo");
        ctx.Services.AddSingleton<TimeProvider>(time);
        ctx.Services.AddSingleton(store);
        ctx.Services.AddSingleton(new PointForecastSource(api, new PointForecastCache(time), time));
        return (ctx, api);
    }

    [Test]
    public async Task ShowsTheComingDayAtTheTappedPosition()
    {
        var (ctx, api) = Context();
        using var _ = ctx;

        var cut = ctx.Render<WeatherHereSheet>(p => p
            .Add(x => x.Latitude, 47.5)
            .Add(x => x.Longitude, -8.25)
            .Add(x => x.OnDismiss, () => { }));

        cut.WaitForAssertion(() =>
        {
            if (cut.FindAll(".wx-row").Count != WeatherHereSheet.Rows) throw new InvalidOperationException("rows missing");
        }, TimeSpan.FromSeconds(10));
        await Assert.That(cut.Find(".wx-card-title").TextContent).IsEqualTo("47°30.000'N 008°15.000'W");
        await Assert.That(cut.Find(".wx-footer").TextContent).StartsWith("OpenMeteo");

        // Another position format: the title follows, the forecast stays.
        cut.Render(p => p.Add(x => x.PositionFormat, OnaPlotter.Utilities.CoordinateFormat.Dd));
        await Assert.That(cut.Find(".wx-card-title").TextContent).IsEqualTo("47.50000°N 008.25000°W");
        await Assert.That(cut.FindAll(".wx-row").Count).IsEqualTo(WeatherHereSheet.Rows);
        await Assert.That(api.ForecastCalls.Single()).IsEqualTo((47.5, -8.25, PointForecastSource.MinCount));
    }

    [Test]
    public async Task WhileTheForecastIsAskedFor_TheSheetSaysSo()
    {
        var (ctx, api) = Context();
        using var _ = ctx;
        api.Pending = new();

        var cut = ctx.Render<WeatherHereSheet>(p => p.Add(x => x.Latitude, 47.5).Add(x => x.Longitude, -8.25).Add(x => x.OnDismiss, () => { }));

        await Assert.That(cut.Find(".wx-message").TextContent).IsEqualTo("Loading forecast…");
        api.Pending.SetResult();
        await Eventually.Is(() => cut.FindAll(".wx-row").Count == WeatherHereSheet.Rows);
    }

    [Test]
    public async Task ProviderFailure_ShowsItsMessage()
    {
        var (ctx, api) = Context();
        using var _ = ctx;
        api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "fetching / parsing weather data!");

        var cut = ctx.Render<WeatherHereSheet>(p => p
            .Add(x => x.Latitude, 47.5)
            .Add(x => x.Longitude, 8.25)
            .Add(x => x.OnDismiss, () => { }));

        cut.WaitForAssertion(() =>
        {
            if (!cut.Find(".wx-message").TextContent.Contains("fetching / parsing", StringComparison.Ordinal))
                throw new InvalidOperationException("message missing");
        }, TimeSpan.FromSeconds(10));
        await Assert.That(cut.FindAll(".wx-row").Count).IsEqualTo(0);
    }

    // Answers only when the request is given up.
    private sealed class SilentWeatherApi : IWeatherApi
    {
        public CancellationToken Asked { get; private set; }

        public async Task<OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherPoint>>> GetPointForecastAsync(
            double lat, double lon, int count, CancellationToken ct = default)
        {
            Asked = ct;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new System.Diagnostics.UnreachableException();
        }

        public Task<OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherProvider>>> GetProvidersAsync(
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherWarning>>> GetWarningsAsync(
            double lat, double lon, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Test]
    public async Task DismissedWhileTheForecastIsAskedFor_GivesUpTheRequest()
    {
        var (ctx, _) = Context();
        using var __ = ctx;
        var api = new SilentWeatherApi();
        var time = new FakeTimeProvider(Now);
        ctx.Services.AddSingleton(new PointForecastSource(api, new PointForecastCache(time), time));
        ctx.Render<WeatherHereSheet>(p => p.Add(x => x.Latitude, 47.5).Add(x => x.Longitude, -8.25).Add(x => x.OnDismiss, () => { }));

        await ctx.DisposeComponentsAsync();

        await Assert.That(api.Asked.IsCancellationRequested).IsTrue();
        await Assert.That(ctx.Renderer.UnhandledException.IsCompleted).IsFalse();
    }

    [Test]
    public async Task BackdropAndClose_Dismiss()
    {
        var (ctx, _) = Context();
        using var __ = ctx;
        int dismissed = 0;
        var cut = ctx.Render<WeatherHereSheet>(p => p
            .Add(x => x.Latitude, 47.5)
            .Add(x => x.Longitude, 8.25)
            .Add(x => x.OnDismiss, () => dismissed++));

        cut.Find(".shortcuts-overlay").Click();
        await Assert.That(dismissed).IsEqualTo(1);
        cut.Find(".wx-here-actions button").Click();
        await Assert.That(dismissed).IsEqualTo(2);
    }

    [Test]
    public async Task UnitsThatArriveLater_AreInTheRowsAndTheirHeads()
    {
        var (ctx, _) = Context();
        using var _2 = ctx;
        var units = ctx.ShowIn(UnitSystem.NauticalMetric);
        var cut = ctx.Render<WeatherHereSheet>(p => p.Add(x => x.Latitude, 47.5).Add(x => x.Longitude, -8.25).Add(x => x.OnDismiss, () => { }));
        await Eventually.Is(() => cut.FindAll(".wx-row").Count > 0);
        await Assert.That(cut.Find(".wx-kn").TextContent).IsEqualTo("14");

        units.Set(UnitSystem.ImperialUs);

        await Assert.That(cut.Find(".wx-kn").TextContent).IsEqualTo("16");
        await Assert.That(cut.Find(".wx-head").TextContent).Contains("Wind mph");
        await Assert.That(cut.Find(".wx-head").TextContent).Contains("inHg");
    }
}
