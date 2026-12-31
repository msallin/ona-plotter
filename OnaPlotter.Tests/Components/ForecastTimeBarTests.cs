using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Map.Hud;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Weather;
using OnaPlotter.Tests.Engine;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// <see cref="ForecastTimeBar"/> over the real <see cref="ForecastOverlays"/>:
/// when it shows, how each control chooses the time, what it says, and that
/// it renders on its own events only.
/// </summary>
public class ForecastTimeBarTests
{
    private sealed class Rig : IAsyncDisposable
    {
        private readonly BunitContext _ctx = new();
        // A Saturday, ten to twelve in the zone of the boat.
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 26, 10, 50, 0, TimeSpan.Zero));
        public FakeWeatherApi Api { get; } = new();
        public WeatherForecastStore Weather { get; } = new();
        public FakeCurrentsApi Currents { get; } = new();
        public ForecastOverlays Overlays { get; }
        public IRenderedComponent<ForecastTimeBar> Bar { get; }

        public Rig()
        {
            Clock.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("boat", TimeSpan.FromHours(1), "boat", "boat"));
            Weather.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo");
            Api.Forecast = (_, _, count) => OnaPlotter.Services.Api.ApiResult<IReadOnlyList<WeatherPoint>>.Ok(
                [.. Enumerable.Range(0, count).Select(h => new WeatherPoint(new DateTime(2026, 12, 26, 10 , 0, 0, DateTimeKind.Utc).AddHours(h),
                    WindSpeedMs: 5, WindDirectionRad: 1))]);
            Overlays = new ForecastOverlays(new FakeMapLayers(MapLayers.Silent), new PointForecastSource(Api, new PointForecastCache(Clock), Clock),
                Weather, new TidalCurrentSource(Currents, new FakeBaseUrl(), Clock), new FakePageVisibility(), Clock, NullLogger<ForecastOverlays>.Instance);
            Overlays.SetView(new GeoBounds(54, 9.5, 54.6, 10.7), 9);
            _ctx.Services.AddSingleton<TimeProvider>(Clock);
            Bar = _ctx.Render<ForecastTimeBar>(p => p.Add(b => b.Forecasts, Overlays).Add(b => b.OnChoose, step => Overlays.Time.Choose(step)));
        }

        public Rig On()
        {
            Overlays.SetWind(true);
            return this;
        }

        public string Time => Bar.Find(".forecast-bar-time").TextContent;
        public string Title => Bar.Find(".hud-card-name").TextContent;
        public string? Problem => Bar.FindAll(".forecast-bar-problem").SingleOrDefault()?.TextContent;
        public AngleSharp.Dom.IElement Button(string text) => Bar.FindAll("button").Single(b => b.TextContent == text);
        public ValueTask DisposeAsync() => _ctx.DisposeAsync();
    }

    [Test]
    public async Task It_Shows_While_A_Forecast_Is_On_The_Chart()
    {
        await using var rig = new Rig();
        await Assert.That(rig.Bar.FindAll(".forecast-bar")).IsEmpty();
        rig.On();
        await Assert.That(rig.Bar.FindAll(".forecast-bar").Count).IsEqualTo(1);
        rig.Overlays.SetWind(false);
        await Assert.That(rig.Bar.FindAll(".forecast-bar")).IsEmpty();
    }

    [Test]
    public async Task The_Buttons_And_The_Slider_Choose_The_Hour()
    {
        await using var rig = new Rig().On();
        await Assert.That((rig.Time, rig.Problem)).IsEqualTo(("Now", null));
        await Assert.That(rig.Button("-1 h").HasAttribute("disabled")).IsTrue();
        await Assert.That(rig.Button("Now").GetAttribute("aria-pressed")).IsEqualTo("true");
        await Assert.That(rig.Bar.FindAll(".forecast-bar-later")).IsEmpty();

        rig.Button("+1 h").Click();
        await Assert.That(rig.Time).IsEqualTo("Sat 12:00, +10 min");
        await Assert.That(rig.Bar.FindAll(".forecast-bar-later").Count).IsEqualTo(1);

        rig.Bar.Find("input").Input("4");
        await Assert.That(rig.Time).IsEqualTo("Sat 15:00, +3 h");
        await Assert.That(rig.Bar.Find("input").GetAttribute("aria-valuetext")).IsEqualTo("Sat 15:00, +3 h");
        rig.Button("-1 h").Click();
        await Assert.That(rig.Overlays.Time.Step).IsEqualTo(3);

        rig.Bar.Find("input").Input("48");
        await Assert.That(rig.Time).IsEqualTo("Mon 11:00, +47 h");
        await Assert.That(rig.Button("+1 h").HasAttribute("disabled")).IsTrue();
        rig.Bar.Find("input").Input("x");
        rig.Bar.Find("input").Input((string?)null);
        await Assert.That(rig.Time).IsEqualTo("Mon 11:00, +47 h");

        rig.Button("Now").Click();
        await Assert.That((rig.Time, rig.Bar.Find("input").GetAttribute("value"))).IsEqualTo(("Now", "0"));
    }

    [Test]
    public async Task An_Hour_Either_Way_Counts_From_The_Clock_At_The_Tap()
    {
        await using var rig = new Rig().On();
        rig.Bar.Find("input").Input("3");
        // The timers of a sleeping device: the bar has not heard of the new hour.
        rig.Overlays.Time.Run(false);
        rig.Clock.Advance(TimeSpan.FromMinutes(20));

        rig.Button("+1 h").Click();
        await Assert.That(rig.Time).IsEqualTo("Sat 15:00, +3 h");
        rig.Button("-1 h").Click();
        await Assert.That(rig.Time).IsEqualTo("Sat 14:00, +2 h");
    }

    [Test]
    public async Task An_Hour_Ahead_To_The_Minute_Is_Said_In_Hours()
    {
        var now = new DateTime(2026, 12, 26, 11, 0, 0, DateTimeKind.Utc);

        await Assert.That(ForecastBarText.Time(now.AddHours(1), now, TimeZoneInfo.Utc)).IsEqualTo("Sat 12:00, +1 h");
    }

    [Test]
    public async Task It_Follows_The_Clock_And_Renders_With_Nothing_Else()
    {
        await using var rig = new Rig().On();
        rig.Button("+1 h").Click();
        int renders = rig.Bar.RenderCount;

        // The HUD around it renders at every reading.
        rig.Bar.Render(p => p.Add(b => b.Forecasts, rig.Overlays));
        await Assert.That(rig.Bar.RenderCount).IsEqualTo(renders);

        rig.Clock.Advance(TimeSpan.FromMinutes(10));
        await Assert.That(rig.Time).IsEqualTo("Now");
    }

    [Test]
    public async Task It_Says_What_Is_Wrong_With_The_Wind()
    {
        await using var rig = new Rig().On();

        rig.Overlays.SetConnected(false);
        await Assert.That(rig.Problem).IsEqualTo("Wind forecast from 11:50");
        rig.Overlays.SetConnected(true);
        await Assert.That(rig.Problem).IsNull();

        rig.Weather.ApplyAvailability(WeatherAvailability.NoProvider, null);
        await Assert.That(rig.Problem).IsEqualTo("Wind needs a weather provider plugin");
    }

    [Test]
    public async Task It_Says_That_The_Wind_Is_On_Its_Way()
    {
        await using var rig = new Rig();
        rig.Api.Pending = new HeldAnswers();
        rig.On();
        await Assert.That(rig.Bar.FindAll(".forecast-bar-loading").Count).IsEqualTo(1);
        rig.Api.Pending.SetResult();
        rig.Bar.WaitForState(() => rig.Bar.FindAll(".forecast-bar-loading").Count == 0);
    }

    [Test]
    public async Task Two_Forecasts_Share_The_Bar_And_Each_Says_What_Is_Wrong_With_It()
    {
        await using var rig = new Rig().On();
        await Assert.That(rig.Title).IsEqualTo("Wind forecast");
        rig.Currents.Grid = (_, _) => FakeCurrentsApi.Fail(404);

        rig.Overlays.SetCurrent(true);
        await Assert.That((rig.Title, rig.Problem)).IsEqualTo(("Wind and current", "Tidal current needs signalk-tidal-currents v0.4.0+"));

        rig.Weather.ApplyAvailability(WeatherAvailability.NoProvider, null);
        await Assert.That(rig.Bar.FindAll(".forecast-bar-problem").Count).IsEqualTo(2);

        rig.Overlays.SetWind(false);
        await Assert.That((rig.Title, rig.Problem)).IsEqualTo(("Tidal current", "Tidal current needs signalk-tidal-currents v0.4.0+"));
    }

    [Test]
    [Arguments(ForecastState.Stale, 25, "Wind forecast from 11:25 (25 min old)")]
    [Arguments(ForecastState.Stale, 190, "Wind forecast from 08:40 (3 h old)")]
    [Arguments(ForecastState.Stale, 1200, "Wind forecast from 25.12 15:50 (20 h old)")]
    [Arguments(ForecastState.Incomplete, 25, "Wind forecast incomplete")]
    [Arguments(ForecastState.NotLoaded, null, "Wind forecast not loaded")]
    [Arguments(ForecastState.NoForecast, 0, "No wind forecast for this hour")]
    [Arguments(ForecastState.LoginNeeded, null, "Wind forecast: log in to the server")]
    [Arguments(ForecastState.Ready, 300, null)]
    [Arguments(ForecastState.Loading, null, null)]
    [Arguments(ForecastState.Off, null, null)]
    public async Task The_Text_Of_Each_State(ForecastState state, int? minutesOld, string? text)
    {
        var now = new DateTime(2026, 12, 26, 10, 50, 0, DateTimeKind.Utc);
        var zone = TimeZoneInfo.CreateCustomTimeZone("boat", TimeSpan.FromHours(1), "boat", "boat");
        DateTime? fetched = minutesOld is { } m ? now.AddMinutes(-m) : null;
        await Assert.That(ForecastBarText.Problem(ForecastKind.Wind, new ForecastStatus(state, fetched), now, zone)).IsEqualTo(text);
    }

    // The forecast and the matter, for where there is no room: it tells two forecasts apart.
    [Test]
    [Arguments(ForecastKind.Wind, ForecastState.Stale, 190, "Wind: 3 h old")]
    [Arguments(ForecastKind.Current, ForecastState.Stale, 25, "Current: 25 min old")]
    [Arguments(ForecastKind.Wind, ForecastState.Stale, 0, "Wind: no update")]
    [Arguments(ForecastKind.Wind, ForecastState.Stale, 1, "Wind: 1 min old")]
    [Arguments(ForecastKind.Wind, ForecastState.Stale, 60, "Wind: 1 h old")]
    [Arguments(ForecastKind.Wind, ForecastState.Incomplete, 0, "Wind: partial")]
    [Arguments(ForecastKind.Current, ForecastState.NotLoaded, 0, "Current: not loaded")]
    [Arguments(ForecastKind.Wind, ForecastState.NoForecast, 0, "Wind: no data")]
    [Arguments(ForecastKind.Current, ForecastState.NoneInView, 0, "Current: zoom out")]
    [Arguments(ForecastKind.Wind, ForecastState.NoProvider, 0, "Wind: no source")]
    [Arguments(ForecastKind.Current, ForecastState.NoData, 0, "Current: no dataset")]
    [Arguments(ForecastKind.Wind, ForecastState.LoginNeeded, 0, "Wind: log in")]
    [Arguments(ForecastKind.Wind, ForecastState.Ready, 0, null)]
    [Arguments(ForecastKind.Wind, ForecastState.Loading, 0, null)]
    public async Task The_Brief_Text_Names_The_Forecast_And_Its_State(ForecastKind kind, ForecastState state, int minutesOld, string? text)
    {
        var now = TestClock.FixedUtcNow;
        await Assert.That(ForecastBarText.Brief(kind, new ForecastStatus(state, now.AddMinutes(-minutesOld)), now)).IsEqualTo(text);
    }

    [Test]
    [Arguments(ForecastState.Stale, "Tidal current from 11:25 (25 min old)")]
    [Arguments(ForecastState.Incomplete, "Tidal current incomplete")]
    [Arguments(ForecastState.NotLoaded, "Tidal current not loaded")]
    [Arguments(ForecastState.NoForecast, "No tidal current data for this place and time")]
    [Arguments(ForecastState.NoneInView, "Zoom out for the tidal current")]
    [Arguments(ForecastState.NoData, "No tidal current data on the server: open Tidal Currents Manager")]
    [Arguments(ForecastState.LoginNeeded, "Tidal current: log in to the server")]
    [Arguments(ForecastState.Ready, null)]
    public async Task The_Current_Has_Its_Own_Words(ForecastState state, string? text)
    {
        var now = new DateTime(2026, 12, 26, 10, 50, 0, DateTimeKind.Utc);
        var zone = TimeZoneInfo.CreateCustomTimeZone("boat", TimeSpan.FromHours(1), "boat", "boat");
        await Assert.That(ForecastBarText.Problem(ForecastKind.Current, new ForecastStatus(state, now.AddMinutes(-25)), now, zone)).IsEqualTo(text);
    }
}
