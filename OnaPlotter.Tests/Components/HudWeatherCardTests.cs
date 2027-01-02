using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Map.Hud;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the HUD weather card: hidden without a provider, a one-row
/// summary when collapsed, the forecast rows on a tap or with
/// expand-all, "offline" beside a forecast that can't be renewed, and a
/// re-render when the store changes.
/// </summary>
public class HudWeatherCardTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    private static WeatherPointForecast Forecast(double windMs = 7.2) =>
        new(47, 8, Now, Enumerable.Range(0, 24)
            .Select(h => new WeatherPoint(Now.AddHours(h), WindSpeedMs: windMs, PressurePa: 101300))
            .ToList());

    private static (IRenderedComponent<HudWeatherCard> Cut, WeatherForecastStore Store) Render(
        BunitContext ctx, WeatherAvailability availability = WeatherAvailability.Available, bool expandAll = false,
        FakeTimeProvider? clock = null, FakeSignalkClient? client = null)
    {
        var store = new WeatherForecastStore();
        store.ApplyAvailability(availability, "OpenMeteo");
        var time = clock ?? new FakeTimeProvider(Now);
        time.SetLocalTimeZone(TimeZoneInfo.Utc);
        ctx.Services.AddSingleton(store);
        ctx.Services.AddSingleton<ISignalkClient>(client ?? new FakeSignalkClient());
        ctx.Services.AddSingleton<TimeProvider>(time);
        var cut = ctx.Render<HudWeatherCard>(p => p.Add(x => x.ExpandAll, expandAll));
        return (cut, store);
    }

    [Test]
    [Arguments(WeatherAvailability.Unknown)]
    [Arguments(WeatherAvailability.NoProvider)]
    [Arguments(WeatherAvailability.NoWeatherApi)]
    public async Task WithoutProvider_RendersNothing(WeatherAvailability availability)
    {
        using var ctx = new BunitContext();
        var (cut, _) = Render(ctx, availability);

        await Assert.That(cut.FindAll(".hud-wx-card").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Collapsed_ShowsTheSummaryOnly()
    {
        using var ctx = new BunitContext();
        var (cut, store) = Render(ctx);
        store.ApplyForecast(Forecast());
        cut.Render();

        await Assert.That(cut.Find(".hud-wx-summary").TextContent).IsEqualTo("14\u00A0kn\u00A0· →\u00A01013\u00A0hPa");
        await Assert.That(cut.FindAll(".wx-row").Count).IsEqualTo(0);
        await Assert.That(cut.Find(".hud-wx-card").GetAttribute("aria-expanded")).IsEqualTo("false");
    }

    [Test]
    public async Task Offline_IsSaidOnTheCollapsedCard_AndTheOpenOneNamesThePlace()
    {
        using var ctx = new BunitContext();
        var client = new FakeSignalkClient();
        client.Data.ApplyPosition(48, 8);
        var (cut, store) = Render(ctx, client: client);
        store.ApplyForecast(Forecast());
        cut.Render();
        await Assert.That(cut.FindAll(".hud-wx-offline")).IsEmpty();

        store.ApplyFailure(WeatherFailure.Transient, "timeout");
        cut.Render();
        await Assert.That(cut.Find(".hud-wx-offline").TextContent).IsEqualTo("offline");
        await Assert.That(cut.Find(".hud-wx-summary").TextContent).StartsWith("14\u00A0kn");

        cut.Find(".hud-wx-card").Click();
        await Assert.That(cut.Find(".wx-message").TextContent)
            .IsEqualTo("Offline, forecast from 12:00 for a place 60.04 nm away");
    }

    [Test]
    public async Task BeforeTheFirstForecast_SaysLoading()
    {
        using var ctx = new BunitContext();
        var (cut, _) = Render(ctx);

        await Assert.That(cut.Find(".hud-wx-summary").TextContent).IsEqualTo("loading…");
    }

    [Test]
    public async Task Tap_ExpandsToFiveRows_SecondTapCollapses()
    {
        using var ctx = new BunitContext();
        var (cut, store) = Render(ctx);
        store.ApplyForecast(Forecast());
        cut.Render();

        cut.Find(".hud-wx-card").Click();
        await Assert.That(cut.FindAll(".wx-row").Count).IsEqualTo(HudWeatherCard.Rows);
        await Assert.That(cut.Find(".hud-wx-card").ClassList.Contains("hud-panel-expanded")).IsTrue();

        cut.Find(".hud-wx-card").Click();
        await Assert.That(cut.FindAll(".wx-row").Count).IsEqualTo(0);
    }

    [Test]
    public async Task ExpandAll_IsOpen_AndTapsDoNotCollapse()
    {
        using var ctx = new BunitContext();
        var (cut, store) = Render(ctx, expandAll: true);
        store.ApplyForecast(Forecast());
        cut.Render();

        cut.Find(".hud-wx-card").Click();

        await Assert.That(cut.FindAll(".wx-row").Count).IsEqualTo(HudWeatherCard.Rows);
    }

    [Test]
    [Arguments("Enter")]
    [Arguments(" ")]
    public async Task EnterAndSpace_OpenAndCloseTheCard(string key)
    {
        using var ctx = new BunitContext();
        var (cut, store) = Render(ctx);
        store.ApplyForecast(Forecast());
        cut.Render();

        cut.Find(".hud-wx-card").KeyDown(key);
        await Assert.That(cut.FindAll(".wx-row").Count).IsEqualTo(HudWeatherCard.Rows);

        cut.Find(".hud-wx-card").KeyDown(key);
        await Assert.That(cut.FindAll(".wx-row")).IsEmpty();
    }

    [Test]
    public async Task Escape_OnlyCloses_AndOtherKeysDoNothing()
    {
        using var ctx = new BunitContext();
        var (cut, store) = Render(ctx);
        store.ApplyForecast(Forecast());
        cut.Render();

        cut.Find(".hud-wx-card").KeyDown("a");
        cut.Find(".hud-wx-card").KeyDown("Escape");
        await Assert.That(cut.FindAll(".wx-row")).IsEmpty();

        cut.Find(".hud-wx-card").Click();
        cut.Find(".hud-wx-card").KeyDown("a");
        await Assert.That(cut.FindAll(".wx-row").Count).IsEqualTo(HudWeatherCard.Rows);
        cut.Find(".hud-wx-card").KeyDown("Escape");
        await Assert.That(cut.FindAll(".wx-row")).IsEmpty();
    }

    [Test]
    [Arguments(WeatherFailure.Auth, "log in to Signal K")]
    [Arguments(WeatherFailure.ProviderError, "unavailable")]
    public async Task WithoutAForecast_TheRowSaysWhy(WeatherFailure failure, string summary)
    {
        using var ctx = new BunitContext();
        var (cut, store) = Render(ctx);

        store.ApplyFailure(failure, "refused");
        cut.Render();

        await Assert.That(cut.Find(".hud-wx-summary").TextContent).IsEqualTo(summary);
    }

    [Test]
    public async Task AForecastThatHasAllPassed_IsNoForecast()
    {
        using var ctx = new BunitContext();
        var (cut, store) = Render(ctx, clock: new FakeTimeProvider(Now.AddDays(2)));

        store.ApplyForecast(Forecast());
        cut.Render();

        await Assert.That(cut.Find(".hud-wx-summary").TextContent).IsEqualTo("no forecast");
    }

    [Test]
    public async Task StoreChange_ReRenders()
    {
        using var ctx = new BunitContext();
        var (cut, store) = Render(ctx);
        store.ApplyForecast(Forecast());

        cut.WaitForAssertion(() =>
        {
            if (cut.Find(".hud-wx-summary").TextContent != "14\u00A0kn\u00A0· →\u00A01013\u00A0hPa")
                throw new InvalidOperationException("not re-rendered");
        }, TimeSpan.FromSeconds(10));

        store.ApplyForecast(Forecast(windMs: 15));
        cut.WaitForAssertion(() =>
        {
            if (!cut.Find(".hud-wx-summary").TextContent.StartsWith("29\u00A0kn", StringComparison.Ordinal))
                throw new InvalidOperationException("not re-rendered");
        }, TimeSpan.FromSeconds(10));
        await Assert.That(cut.Find(".hud-wx-summary").TextContent).StartsWith("29\u00A0kn");
    }

    [Test]
    public async Task PassedRowsDropOff_WithoutAStoreChange()
    {
        using var ctx = new BunitContext();
        var clock = new FakeTimeProvider(Now);
        var (cut, store) = Render(ctx, expandAll: true, clock: clock);
        store.ApplyForecast(Forecast());
        cut.WaitForAssertion(() =>
        {
            if (cut.Find(".wx-row .wx-time").TextContent != "12:00") throw new InvalidOperationException("not rendered");
        }, TimeSpan.FromSeconds(10));
        int changes = 0;
        store.Changed += () => changes++;

        // An outage: no fetch, no store change, just time passing.
        clock.Advance(TimeSpan.FromMinutes(31));

        cut.WaitForAssertion(() =>
        {
            if (cut.Find(".wx-row .wx-time").TextContent != "13:00") throw new InvalidOperationException("row still shown");
        }, TimeSpan.FromSeconds(10));
        await Assert.That(changes).IsEqualTo(0);
    }

    [Test]
    public async Task Dispose_StopsTheClockRefresh()
    {
        using var ctx = new BunitContext();
        var clock = new FakeTimeProvider(Now);
        var (cut, store) = Render(ctx, clock: clock);
        store.ApplyForecast(Forecast());
        cut.WaitForAssertion(() =>
        {
            if (!cut.Find(".hud-wx-summary").TextContent.Contains("kn", StringComparison.Ordinal))
                throw new InvalidOperationException("not rendered");
        }, TimeSpan.FromSeconds(10));
        cut.Instance.Dispose();
        int renders = cut.RenderCount;

        clock.Advance(TimeSpan.FromMinutes(5));

        await Assert.That(cut.RenderCount).IsEqualTo(renders);
    }
}
