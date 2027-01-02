using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using Bunit;
using Microsoft.JSInterop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Weather;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The Dashboard over a live feed: when it draws, what it says while
/// something is silent or missing, and what it builds.</summary>
public sealed class DashboardTests
{
    private sealed class Rig : IAsyncDisposable
    {
        private readonly BunitContext _ctx = new();

        public FakeTimeProvider Clock { get; } = TestClock.New();
        public SignalkClient Client { get; }

        public FakeSettings Settings { get; } = new();
        public RecordingLogger<Dashboard> Log { get; } = new();

        public Rig()
        {
            Client = new SignalkClient(new FakeBaseUrl(), NullLoggerFactory.Instance, new NavigationData(Clock), new TrackBuffer(Clock),
                TestAis.Store(Clock), ApiTestHelpers.MockClient(_ => new HttpResponseMessage(HttpStatusCode.NotFound)), Settings,
                new ServerNotificationStore(TestClock.New()), TestAis.Atons(Clock), new OnaPlotter.Services.Radar.RadarStateStore(Clock, new FakeBaseUrl()),
                Clock, tokens: new FakeTokens(), connect: (_, _) => Task.FromResult<WebSocket>(new FakeStreamSocket()));
            StaleBadgesTests.AddDashboardServices(_ctx, Client, Clock, Settings);
            _ctx.Services.AddSingleton<ILogger<Dashboard>>(Log);
        }

        public IRenderedComponent<Dashboard> Open() => _ctx.Render<Dashboard>();

        public WeatherForecastStore Weather => _ctx.Services.GetRequiredService<WeatherForecastStore>();

        /// <summary>A forecast of the active route, planned over these
        /// waypoints.</summary>
        public RouteForecastService ForecastRoute(string href, double[][] waypoints)
        {
            var routes = new FakeRouteApi { CoordsByHref = { [href] = waypoints } };
            var weather = new FakeWeatherApi
            {
                Forecast = (_, _, _) => ApiResult<IReadOnlyList<WeatherPoint>>.Ok(
                    [.. Enumerable.Range(0, 48).Select(h => new WeatherPoint(Clock.GetUtcNow().UtcDateTime.AddHours(h), WindSpeedMs: 7))]),
            };
            var service = new RouteForecastService(routes,
                new PointForecastSource(weather, new PointForecastCache(Clock), Clock), Client, new FakeUnitPreferences(), () => 3.0,
                Clock, NullLogger<RouteForecastService>.Instance);
            _ctx.Services.AddSingleton(service);
            return service;
        }

        public Task LoadPolar(string csv) => _ctx.Services.GetRequiredService<IPolarService>().ImportAsync(csv);

        public void UseScripts(IJSRuntime scripts) => _ctx.Services.AddSingleton(scripts);

        public void OnAPhone() => _ctx.JSInterop.SetupModule("./js/platform/viewport.js").Setup<bool>("isMobile").SetResult(true);

        public void Receive(string path, double value) => Receive(path, value.ToString(CultureInfo.InvariantCulture));

        /// <summary>What arrives now is on the page: past the render
        /// throttle.</summary>
        public async Task Show(IRenderedComponent<Dashboard> page, Action arrives)
        {
            await page.InvokeAsync(arrives);
            await page.InvokeAsync(() => Clock.Advance(TimeSpan.FromMilliseconds(250)));
        }

        public void Receive(string path, DateTime utc) => Receive(path, $"\"{utc:O}\"");

        /// <summary>A route the server activated, and the waypoint the boat
        /// goes to.</summary>
        public void Activate(string route, double latitude, double longitude)
        {
            Receive("navigation.course.activeRoute", route);
            Receive("navigation.course.nextPoint.position", $$"""{"latitude":{{latitude.ToString(CultureInfo.InvariantCulture)}},"longitude":{{longitude.ToString(CultureInfo.InvariantCulture)}}}""");
        }

        public void Receive(string path, string json) => Client.ProcessMessage(
            $$"""{"context":"vessels.self","updates":[{"$source":"bus","timestamp":"{{Clock.GetUtcNow():O}}","values":[{"path":"{{path}}","value":{{json}} }]}]}""");

        public async ValueTask DisposeAsync()
        {
            await _ctx.DisposeAsync();
            await Client.DisposeAsync();
        }
    }

    /// <summary>The viewport script of a phone, which notes that it was let
    /// go.</summary>
    private sealed class PhoneScript : IJSRuntime, IJSObjectReference
    {
        public bool Disposed { get; private set; }

        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) =>
            Fails && identifier == "isMobile"
                ? ValueTask.FromException<T>(new JSException("no matchMedia"))
                : ValueTask.FromResult((T)(object)(identifier == "import" ? this : true));

        // The analyser (BL0016) wants every interop call in a try.
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            try { return InvokeAsync<T>(identifier, args); }
            catch (JSDisconnectedException) { throw; }
        }

        public bool Fails { get; init; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task TheViewportScript_IsLetGo_AfterItsOneAnswer()
    {
        await using var rig = new Rig();
        var phone = new PhoneScript();
        rig.UseScripts(phone);

        rig.Open();

        await Assert.That(phone.Disposed).IsTrue();
    }

    private static string Sog(IRenderedComponent<Dashboard> page) => page.Find(".metric-xl").TextContent.Trim();

    private static AngleSharp.Dom.IElement Section(IRenderedComponent<Dashboard> page, string title) =>
        page.FindAll("details.dashboard-section").Single(d => d.QuerySelector(".page-section-header")!.ChildNodes[0].TextContent.Trim() == title);

    private static int Cards(IRenderedComponent<Dashboard> page, string title) => Section(page, title).QuerySelectorAll(".card").Length;

    [Test]
    [Arguments(null, 6.0, 3.0, "Waiting for TWA")]
    [Arguments(0.9, null, 3.0, "Waiting for TWS")]
    [Arguments(null, null, null, "Waiting for TWA, TWS and boat speed")]
    [Arguments(0.9, null, null, "Waiting for TWS and boat speed")]
    [Arguments(0.9, 6.0, null, "needs boat speed, by SOG")]
    [Arguments(0.0, 6.0, 3.0, "No target for this wind")]
    public async Task ThePolarCard_NamesWhatIsMissing(double? twa, double? tws, double? sog, string words)
    {
        await using var rig = new Rig();
        // Head to wind the polar gives no speed.
        await rig.LoadPolar("TWA,10\n0,0\n90,6");
        if (twa is double angle) rig.Receive("environment.wind.angleTrueWater", angle);
        if (tws is double wind) rig.Receive("environment.wind.speedTrue", wind);
        if (sog is double speed) rig.Receive("navigation.speedOverGround", speed);

        var page = rig.Open();

        await Assert.That(Section(page, "Polar performance").TextContent).Contains(words);
    }

    [Test]
    [Arguments(10.0, "depth-ok")]
    [Arguments(8.5, "depth-warn")]
    [Arguments(5.0, "depth-danger")]
    public async Task ThePerformance_IsColouredByHowCloseTheBoatSailsToHerPolar(double knots, string colour)
    {
        await using var rig = new Rig();
        await rig.LoadPolar("TWA,10\n40,10\n150,10");
        rig.Receive("environment.wind.angleTrueWater", 1.5);
        rig.Receive("environment.wind.speedTrue", Unit.Knots.ToSi(10));
        rig.Receive("navigation.speedOverGround", Unit.Knots.ToSi(knots));

        var page = rig.Open();

        await Assert.That(Section(page, "Polar performance").QuerySelector(".metric-xl")!.ClassList).Contains(colour);
    }

    [Test]
    public async Task OnAPhone_OnlyThePrimarySection_HasItsCards()
    {
        await using var rig = new Rig();
        rig.OnAPhone();
        var page = rig.Open();

        await Assert.That(Cards(page, "Primary")).IsEqualTo(3);
        await Assert.That(Cards(page, "Wind")).IsEqualTo(0);
        await Assert.That(Cards(page, "Navigation")).IsEqualTo(0);
        await Assert.That(Section(page, "Wind").QuerySelector("summary")).IsNotNull();
    }

    [Test]
    public async Task AClosedSection_HasItsCards_AfterATap_AndKeepsThemOverNewData()
    {
        await using var rig = new Rig();
        rig.OnAPhone();
        var page = rig.Open();

        Section(page, "Wind").QuerySelector("summary")!.Click();
        await Assert.That(Cards(page, "Wind")).IsEqualTo(4);
        await Assert.That(Section(page, "Wind").HasAttribute("open")).IsTrue();

        await page.InvokeAsync(() => rig.Receive("environment.wind.speedApparent", Unit.Knots.ToSi(12)));
        await Assert.That(Section(page, "Wind").TextContent).Contains("12.0");

        Section(page, "Wind").QuerySelector("summary")!.Click();
        await Assert.That(Cards(page, "Wind")).IsEqualTo(0);
    }

    [Test]
    public async Task ABurstOfValues_IsDrawnAtOnce_AndOnceMoreAtTheEndOfTheInterval()
    {
        await using var rig = new Rig();
        var page = rig.Open();

        await page.InvokeAsync(() =>
        {
            for (int knots = 1; knots <= 5; knots++)
                rig.Receive("navigation.speedOverGround", Unit.Knots.ToSi(knots));
        });
        await Assert.That(Sog(page)).StartsWith("1.0");

        await page.InvokeAsync(() => rig.Clock.Advance(TimeSpan.FromMilliseconds(250)));
        await Assert.That(Sog(page)).StartsWith("5.0");
    }

    [Test]
    public async Task ThePosition_BringsItsOwnTwoParagraphs()
    {
        await using var rig = new Rig();
        var page = rig.Open();

        var card = page.FindAll(".card-body").Single(c => c.TextContent.Contains("Position"));

        await Assert.That(card.QuerySelectorAll("p").Length).IsEqualTo(2);
    }

    [Test]
    public async Task APosition_ThatAgesOut_IsMarkedStale_WithoutAnotherReading()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        await page.InvokeAsync(() => rig.Receive("navigation.position", """{"latitude":54,"longitude":11}"""));
        await Assert.That(page.FindAll(".dash-stale")).IsEmpty();

        // In steps, so that the client's watch looks at each second.
        await page.InvokeAsync(() =>
        {
            for (int second = 0; second <= InstrumentFreshness.PositionStaleAfter.TotalSeconds + 1; second++)
                rig.Clock.Advance(TimeSpan.FromSeconds(1));
        });

        await Assert.That(page.Markup).Contains("No live fix");
        await Assert.That(page.FindAll(".dash-stale").Count).IsEqualTo(2);
    }

    [Test]
    public async Task AConnect_WithoutADelta_IsNoLongerOffline()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        await Assert.That(page.Markup).Contains("Offline");

        await page.InvokeAsync(() => rig.Client.StartAsync());

        page.WaitForAssertion(() => page.Find(".loading-state"));
        await Assert.That(page.Markup).DoesNotContain("Offline");
    }

    [Test]
    public async Task AReadingThatCannotBeShown_IsLogged_AndCostsNothingElse()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        rig.Settings.PositionFormatFails = true;

        await page.InvokeAsync(() => rig.Receive("navigation.speedOverGround", 3));

        await Assert.That(rig.Log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
    }

    [Test]
    public async Task AViewportThatCannotBeAsked_LeavesEverySectionOpen_AndLetsTheScriptGo()
    {
        await using var rig = new Rig();
        var script = new PhoneScript { Fails = true };
        rig.UseScripts(script);

        var page = rig.Open();

        await Assert.That(Cards(page, "Wind")).IsEqualTo(4);
        await Assert.That(script.Disposed).IsTrue();
    }

    [Test]
    public async Task AReadingThatLooksTheSame_IsNotDrawnAgain()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        await page.InvokeAsync(() => rig.Receive("environment.depth.belowKeel", 4.21));
        int renders = page.RenderCount;

        await page.InvokeAsync(() =>
        {
            rig.Clock.Advance(TimeSpan.FromMilliseconds(250));
            rig.Receive("environment.depth.belowKeel", 4.22);
        });

        await Assert.That(page.RenderCount).IsEqualTo(renders);
    }

    [Test]
    [Arguments("environment.depth.belowTransducer")]
    [Arguments("environment.depth.belowSurface")]
    public async Task ADepthThatFellSilent_IsNamed_WhicheverSensorItWas(string path)
    {
        await using var rig = new Rig();
        var page = rig.Open();
        await page.InvokeAsync(() => rig.Receive(path, 4));

        await page.InvokeAsync(() =>
        {
            for (int second = 0; second <= 60; second++) rig.Clock.Advance(TimeSpan.FromSeconds(1));
        });

        await Assert.That(Section(page, "Primary").TextContent).Contains("No live depth");
    }

    private static string Text(AngleSharp.Dom.IElement element) =>
        string.Join(' ', element.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Card(IRenderedComponent<Dashboard> page, string section, string label) =>
        Text(Section(page, section).QuerySelectorAll(".card-body").Single(c => c.QuerySelector("h6")!.TextContent.Trim() == label));

    private static bool Has(IRenderedComponent<Dashboard> page, string section, string label) =>
        Section(page, section).QuerySelectorAll("h6").Any(h => h.TextContent.Trim() == label);

    [Test]
    public async Task TheWindAngles_ReadOffTheBowWithTheirSide_AsInTheHud()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        await Assert.That(Card(page, "Wind", "AWA")).IsEqualTo("AWA --°");

        await rig.Show(page, () =>
        {
            rig.Receive("environment.wind.angleApparent", -30 * GeoMath.DegToRad);
            rig.Receive("environment.wind.angleTrueWater", 135 * GeoMath.DegToRad);
        });

        await Assert.That(Card(page, "Wind", "AWA")).IsEqualTo("AWA 30° PORT");
        await Assert.That(Card(page, "Wind", "TWA")).IsEqualTo("TWA 135° STBD");
    }

    [Test]
    public async Task TheTide_TellsTheHeight_TheNextHighAndLow_AndTheStation()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        var now = rig.Clock.GetUtcNow().UtcDateTime;
        await Assert.That(page.Markup).DoesNotContain("Height now");

        await rig.Show(page, () =>
        {
            rig.Receive("environment.tide.stationName", "\"Kiel\"");
            rig.Receive("environment.tide.stationDistance", 4200);
            rig.Receive("environment.tide.heightNow", 1.2);
            rig.Receive("environment.tide.heightHigh", 2.5);
            rig.Receive("environment.tide.heightLow", 0.4);
            rig.Receive("environment.tide.timeHigh", now.AddMinutes(125));
            rig.Receive("environment.tide.timeLow", now.AddMinutes(31));
        });

        await Assert.That(Text(Section(page, "Tide").QuerySelector(".page-section-header")!)).Contains("Kiel · 4.2 km");
        await Assert.That(page.Markup).DoesNotContain("far station");
        await Assert.That(Card(page, "Tide", "Height now")).Contains("1.2m above chart datum");
        await Assert.That(Card(page, "Tide", "Next HW")).Contains("2.5 m, in 2h04").And.Contains($"{now.AddMinutes(125).ToLocalTime():HH:mm}");
        await Assert.That(Card(page, "Tide", "Next LW")).Contains("0.4 m, in 30m").And.Contains($"{now.AddMinutes(31).ToLocalTime():HH:mm}");
    }

    [Test]
    public async Task ATideStationFarAway_IsSaidToBeLessReliable()
    {
        await using var rig = new Rig();
        var page = rig.Open();

        await rig.Show(page, () =>
        {
            rig.Receive("environment.tide.stationDistance", TidePrediction.FarStationMeters + 1);
            rig.Receive("environment.tide.heightNow", 1);
        });

        await Assert.That(Text(Section(page, "Tide"))).Contains("far station, less reliable");
    }

    [Test]
    [Arguments("environment.tide.timeHigh", "Next HW")]
    [Arguments("environment.tide.timeLow", "Next LW")]
    public async Task ATideTimeAlone_HasItsCard_WithoutAHeight_AndNoneOnceItIsPast(string path, string label)
    {
        await using var rig = new Rig();
        var page = rig.Open();

        await page.InvokeAsync(() => rig.Receive(path, rig.Clock.GetUtcNow().UtcDateTime.AddHours(1)));

        await Assert.That(Card(page, "Tide", label)).EndsWith("in 1h");
        await Assert.That(Has(page, "Tide", "Height now")).IsFalse();

        await rig.Show(page, () => rig.Receive(path, rig.Clock.GetUtcNow().UtcDateTime.AddMinutes(-1)));

        await Assert.That(Has(page, "Tide", label)).IsFalse();
    }

    [Test]
    public async Task TheTide_IsNotShown_WhenTheHelmHidIt()
    {
        await using var rig = new Rig();
        rig.Settings.TideVisible = false;
        var page = rig.Open();

        await page.InvokeAsync(() => rig.Receive("environment.tide.heightNow", 1.2));

        await Assert.That(page.Markup).DoesNotContain("Tide");
    }

    [Test]
    public async Task TheActiveRoute_HasItsName_AndACardForEachValueThatIsThere()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        await Assert.That(page.Markup).DoesNotContain("DTG");

        await rig.Show(page, () =>
        {
            rig.Activate("""{"href":"/resources/routes/r1","name":"Home leg"}""", 54.1, 11);
            rig.Receive("navigation.course.calcValues.distance", Unit.NauticalMiles.ToSi(2));
            rig.Receive("navigation.course.calcValues.bearingTrue", 90 * GeoMath.DegToRad);
        });

        await Assert.That(Card(page, "Home leg", "DTG")).IsEqualTo("DTG 2.00nm");
        await Assert.That(Card(page, "Home leg", "BRG")).IsEqualTo("BRG 090°T");
        foreach (var missing in new[] { "VMG", "XTE", "TTG", "ETA" })
            await Assert.That(Has(page, "Home leg", missing)).IsFalse();

        await rig.Show(page, () =>
        {
            rig.Receive("navigation.course.calcValues.velocityMadeGood", Unit.Knots.ToSi(4));
            rig.Receive("navigation.course.calcValues.crossTrackError", 20);
            rig.Receive("navigation.course.calcValues.timeToGo", 3900);
        });

        await Assert.That(Card(page, "Home leg", "VMG")).IsEqualTo("VMG 4.0kn");
        await Assert.That(Card(page, "Home leg", "XTE")).StartsWith("XTE 20");
        await Assert.That(Card(page, "Home leg", "TTG")).IsEqualTo("TTG 1h05m");
        await Assert.That(Card(page, "Home leg", "ETA")).IsEqualTo($"ETA {Format.Eta(3900, rig.Clock.GetLocalNow())}");
    }

    [Test]
    public async Task AGoTo_WithoutARouteName_IsStillTheActiveRoute()
    {
        await using var rig = new Rig();
        var page = rig.Open();

        await page.InvokeAsync(() => rig.Receive("navigation.course.nextPoint.position", """{"latitude":54,"longitude":11}"""));

        await Assert.That(Has(page, "Active route", "DTG")).IsTrue();
    }

    [Test]
    public async Task TheRouteForecast_IsOfTheRouteAndTheDirectionTheBoatSails()
    {
        const string Href = "/resources/routes/r1";
        await using var rig = new Rig();
        var forecast = rig.ForecastRoute(Href, [[54.0, 11.0], [54.1, 11.0]]);
        rig.Weather.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo");
        var page = rig.Open();
        await Assert.That(page.Markup).DoesNotContain("Route forecast");

        await rig.Show(page, () =>
        {
            rig.Receive("navigation.position", """{"latitude":53.9,"longitude":11}""");
            rig.Activate($$"""{"href":"{{Href}}","pointIndex":0}""", 54, 11);
        });
        await page.InvokeAsync(() => forecast.TickAsync(mayFetch: true, default));

        await Assert.That(Text(Section(page, "Route forecast"))).Contains("WP 1").And.Contains("WP 2");

        await rig.Show(page, () => rig.Receive("navigation.course.activeRoute", $$"""{"href":"{{Href}}","reverse":true}"""));

        await Assert.That(Text(Section(page, "Route forecast"))).Contains("Waiting for the route forecast");

        await rig.Show(page, () => rig.Receive("navigation.course.activeRoute", """{"href":"/resources/routes/r2","reverse":false}"""));

        await Assert.That(Text(Section(page, "Route forecast"))).Contains("Waiting for the route forecast");
    }

    private static WeatherPointForecast ForecastAt(Rig rig, double latitude)
    {
        var now = rig.Clock.GetUtcNow().UtcDateTime;
        return new(latitude, 11, now, [.. Enumerable.Range(0, 24).Select(h => new WeatherPoint(now.AddHours(h), WindSpeedMs: 5))]);
    }

    private static string Weather(IRenderedComponent<Dashboard> page) => Text(Section(page, "Weather"));

    private static string FirstTime(IRenderedComponent<Dashboard> page) => Section(page, "Weather").QuerySelector(".wx-time")!.TextContent;

    [Test]
    public async Task TheForecast_IsShown_OnlyWithAProvider_AndItsRowsMoveOnWithTheClock()
    {
        await using var rig = new Rig();
        var page = rig.Open();
        await Assert.That(page.Markup).DoesNotContain("dash-weather");
        // Without a provider the clock redraws nothing.
        await page.InvokeAsync(() => rig.Clock.Advance(TimeSpan.FromMinutes(1)));
        int renders = page.RenderCount;
        await page.InvokeAsync(() => rig.Clock.Advance(TimeSpan.FromMinutes(1)));
        await Assert.That(page.RenderCount).IsEqualTo(renders);

        await page.InvokeAsync(() => rig.Weather.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo"));
        await Assert.That(Weather(page)).Contains("Loading forecast");

        await page.InvokeAsync(() => rig.Weather.ApplyForecast(ForecastAt(rig, 54)));
        string first = FirstTime(page);

        await page.InvokeAsync(() =>
        {
            for (int minute = 0; minute < 180; minute++) rig.Clock.Advance(TimeSpan.FromMinutes(1));
        });

        await Assert.That(FirstTime(page)).IsNotEqualTo(first);
    }

    [Test]
    public async Task AnOfflineForecast_SaysThatItIsForAnotherPlace_OnceTheBoatsIsKnown()
    {
        await using var rig = new Rig();
        rig.Weather.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo");
        rig.Weather.ApplyForecast(ForecastAt(rig, 54));
        rig.Weather.ApplyFailure(WeatherFailure.ProviderError, "down");
        var page = rig.Open();
        await Assert.That(Weather(page)).DoesNotContain("for a place");

        await rig.Show(page, () => rig.Receive("navigation.position", """{"latitude":55,"longitude":11}"""));

        await Assert.That(Weather(page)).Contains("for a place");
    }
}
