using System.Globalization;
using System.Net;
using System.Text;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Map;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Weather;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The forecast wind and the tidal current on the Map page: switched in
/// the Layers panel, kept for the next visit, their time chosen in the bar over
/// the chart.</summary>
public class MapPageForecastTests
{
    // A server whose forecast is n m/s in the nth hour from now.
    private static async Task<MapPageFixture> OpenAsync(bool on = false, WeatherAvailability availability = WeatherAvailability.Available,
        bool render = true)
    {
        var page = new MapPageFixture();
        page.Settings.WindForecastVisible = on;
        page.Weather.ApplyAvailability(availability, "OpenMeteo");
        page.Answer = request => request.RequestUri!.AbsolutePath.EndsWith("/forecasts/point", StringComparison.Ordinal)
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Hours(page), Encoding.UTF8, "application/json") })
            : null;
        return render ? await page.RenderAsync() : page;
    }

    private static string Hours(MapPageFixture page)
    {
        var now = page.Time.GetUtcNow();
        var from = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerHour));
        return "[" + string.Join(',', Enumerable.Range(0, 50).Select(h =>
            $$$"""{"date":"{{{from.AddHours(h):yyyy-MM-ddTHH:mm:ssZ}}}","wind":{"speedTrue":{{{h}}},"directionTrue":1}}""")) + "]";
    }

    private static IReadOnlyList<FlowSymbol> Shown(MapPageFixture page) =>
        (IReadOnlyList<FlowSymbol>?)page.Log.LastOrDefault(c => c.Function == "Set")?.Arguments[0] ?? [];

    private static (RangeScaleCover, bool) Covers(MapPageFixture page) =>
        page.LastCall("SetCovered") is [RangeScaleCover card, bool covered] ? (card, covered) : default;

    private static bool Bar(MapPageFixture page) => page.Cut.FindAll(".forecast-bar").Count == 1;

    [Test]
    public async Task The_Switch_Puts_The_Wind_And_Its_Time_On_The_Chart_And_Takes_Them_Off()
    {
        await using var page = await OpenAsync();
        await Assert.That(Bar(page)).IsFalse();

        await page.ToggleLayerAsync("Weather", "Wind forecast", true);
        await page.Until(() => Bar(page) && Shown(page).Count > 8);
        await Assert.That(Covers(page)).IsEqualTo((RangeScaleCover.ForecastBar, true));

        var now = Shown(page);
        await page.Cut.InvokeAsync(() => page.Cut.Find(".forecast-bar input").Input("7"));
        await page.Until(() => Shown(page).Count == now.Count && Shown(page).All(s => s.SpeedMs == 7));
        // A call keeps what it was made with.
        await Assert.That(now.All(s => s.SpeedMs == 0)).IsTrue();

        await page.ToggleLayerAsync("Weather", "Wind forecast", false);
        await page.Until(() => !Bar(page));
        await Assert.That(page.Calls["Clear"]).IsEqualTo(1);
        await Assert.That(Covers(page)).IsEqualTo((RangeScaleCover.ForecastBar, false));
        await Assert.That(page.Told).IsEmpty();
    }

    [Test]
    public async Task Another_Time_Renders_The_Bar_But_Not_The_Page()
    {
        await using var page = await OpenAsync();
        await page.ToggleLayerAsync("Weather", "Wind forecast", true);
        await page.Until(() => Shown(page).Count > 8 && page.Cut.FindAll(".forecast-bar-loading").Count == 0);
        var hud = page.Cut.FindComponent<MapHud>().Instance;
        // Unannounced, so that only a render of the page hands it on.
        page.Settings.DepthAlarmThreshold = 4.5;

        await page.Cut.InvokeAsync(() => page.Cut.Find(".forecast-bar input").InputAsync("7"));

        await Assert.That(page.Cut.Find(".forecast-bar input").GetAttribute("value")).IsEqualTo("7");
        await Assert.That(hud.DepthAlarmThreshold).IsNotEqualTo(4.5);
        await page.ClickAsync("Layers panel");
        await page.Until(() => hud.DepthAlarmThreshold == 4.5);
    }

    [Test]
    public async Task A_Visit_Starts_With_The_Wind_Of_The_Last_One()
    {
        await using var page = await OpenAsync(on: true);
        await page.Until(() => Bar(page) && Shown(page).Count > 8);
        await Assert.That(page.Cut.Find(".forecast-bar-time").TextContent).IsEqualTo("Now");
    }

    [Test]
    [Arguments(WeatherAvailability.NoProvider)]
    [Arguments(WeatherAvailability.NoWeatherApi)]
    public async Task Switched_On_Without_A_Provider_It_Names_The_Plugin(WeatherAvailability none)
    {
        await using var page = await OpenAsync(availability: none);

        await page.ToggleLayerAsync("Weather", "Wind forecast", true);

        await Assert.That(page.Told.Single()).Contains("@signalk/open-meteo-provider");
        await page.Until(() => page.Cut.FindAll(".forecast-bar-problem").Count == 1);
    }

    [Test]
    public async Task A_Chart_That_Cannot_Draw_It_Tells_The_Helm_And_The_Page_Goes_On()
    {
        await using var page = await OpenAsync();
        page.Fail("Set");

        await page.ToggleLayerAsync("Weather", "Wind forecast", true);

        await Assert.That(page.Told.Single()).Contains("Show the wind forecast");
    }

    [Test]
    public async Task A_Link_That_Goes_And_Comes_Shows_In_The_Bar()
    {
        await using var page = await OpenAsync(on: true);
        await page.Until(() => Shown(page).Count > 8 && page.Cut.FindAll(".forecast-bar-loading").Count == 0);

        await page.Cut.InvokeAsync(() =>
        {
            page.Signalk.MarkConnectionClosed();
            page.Signalk.RaiseConnectionChanged();
        });
        await page.Until(() => page.Cut.FindAll(".forecast-bar-problem").Count == 1);

        await page.Cut.InvokeAsync(() =>
        {
            page.Signalk.MarkConnectionOpened();
            page.Signalk.RaiseConnectionChanged();
        });
        await page.Until(() => page.Cut.FindAll(".forecast-bar-problem").Count == 0);
    }

    [Test]
    public async Task A_Link_That_Comes_While_The_Page_Starts_Is_Not_Missed()
    {
        await using var page = await OpenAsync(on: true, render: false);
        var engine = new TaskCompletionSource();
        page.EngineGate = engine.Task;
        await page.OpenAsync();
        page.Signalk.MarkConnectionClosed();
        // After the forecasts were told of the link, before the page listens to it.
        page.During("SetSignalKBaseUrl", page.Signalk.MarkConnectionOpened);

        engine.SetResult();
        await page.ReadyAsync();

        await page.Until(() => Shown(page).Count > 8 && page.Cut.FindAll(".forecast-bar-problem").Count == 0);
    }

    [Test]
    public async Task A_Visit_Without_A_Link_Asks_The_Server_For_No_Forecast()
    {
        await using var page = await OpenAsync(on: true, render: false);
        var server = page.Answer!;
        int asked = 0;
        page.Answer = request =>
        {
            var answer = server(request);
            if (answer is not null) asked++;
            return answer;
        };
        var engine = new TaskCompletionSource();
        page.EngineGate = engine.Task;
        await page.OpenAsync();
        page.Signalk.MarkConnectionClosed();

        engine.SetResult();
        await page.ReadyAsync();

        await page.Until(() => Bar(page) && page.Cut.FindAll(".forecast-bar-problem").Count == 1);
        await Assert.That(asked).IsEqualTo(0);
    }

    [Test]
    public async Task At_The_Start_Of_The_App_A_Link_That_Is_Not_Up_Yet_Is_No_Failure()
    {
        await using var page = await OpenAsync(on: true, availability: WeatherAvailability.Unknown, render: false);
        page.Signalk.MarkConnectionClosed();

        await page.RenderAsync();

        await page.Until(() => Bar(page));
        await Assert.That(page.Cut.FindAll(".forecast-bar-problem")).IsEmpty();
        await Assert.That(page.Cut.FindAll(".forecast-bar-loading").Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Chart_That_Cannot_Draw_The_Current_Says_So()
    {
        await using var page = await OpenWithCurrentsAsync(HttpStatusCode.OK);
        page.Fail("Set");

        await page.ToggleLayerAsync("Weather", "Tidal current", true);

        await page.Until(() => page.Told.Any(t => t.Contains("Show the tidal current", StringComparison.Ordinal)));
    }

    [Test]
    [Arguments(HttpStatusCode.OK)]       // the plugin answered, and was removed since
    [Arguments(HttpStatusCode.NotFound)] // named once already
    public async Task The_Plugin_Is_Not_Named_Again_After_The_Server_Has_Told(HttpStatusCode first)
    {
        await using var page = await OpenWithCurrentsAsync(first);
        await page.ToggleLayerAsync("Weather", "Tidal current", true);
        await page.Until(() => page.Cut.FindAll(".forecast-bar-loading").Count == 0);
        await page.Cut.InvokeAsync(() => page.Time.Advance(TimeSpan.FromMinutes(1)));

        AnswerCurrents(page, HttpStatusCode.NotFound);
        await page.Cut.InvokeAsync(page.Signalk.RaiseConnectionChanged);
        // Another hour than any held.
        await page.Cut.InvokeAsync(() => page.Cut.Find(".forecast-bar input").Input("24"));
        await page.Cut.InvokeAsync(() => page.Time.Advance(TimeSpan.FromMinutes(1)));
        await page.Until(() => page.Cut.FindAll(".forecast-bar-problem").Count == 1
            && page.Cut.FindAll(".forecast-bar-loading").Count == 0);

        await Assert.That(page.Told.Count(t => t.Contains("signalk-tidal-currents", StringComparison.Ordinal))).IsEqualTo(0);
    }

    // A server with the plugin, whose current is in the middle of what it is
    // asked for; or with the answer of one without.
    private static async Task<MapPageFixture> OpenWithCurrentsAsync(HttpStatusCode status, bool on = false)
    {
        var page = new MapPageFixture();
        page.Settings.TidalCurrentVisible = on;
        AnswerCurrents(page, status);
        return await page.RenderAsync();
    }

    private static void AnswerCurrents(MapPageFixture page, HttpStatusCode status) =>
        page.Answer = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/currents/grid", StringComparison.Ordinal)) return null;
            double[] box = [.. request.RequestUri.Query.Split("bbox=")[1].Split('&')[0].Split(',').Select(d => double.Parse(d, CultureInfo.InvariantCulture))];
            string body = string.Create(CultureInfo.InvariantCulture,
                $$$"""{"points":[{"latitude":{{{(box[1] + box[3]) / 2}}},"longitude":{{{(box[0] + box[2]) / 2}}},"u":0.5,"v":0}]}""");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        };

    [Test]
    public async Task The_Tidal_Current_Has_A_Switch_Of_Its_Own_And_The_Same_Bar()
    {
        await using var page = await OpenWithCurrentsAsync(HttpStatusCode.OK);

        await page.ToggleLayerAsync("Weather", "Tidal current", true);
        await page.Until(() => Bar(page) && Shown(page) is [{ SpeedMs: 0.5f }] && page.Cut.FindAll(".forecast-bar-loading").Count == 0);
        await Assert.That(page.Cut.Find(".forecast-bar .hud-card-name").TextContent).IsEqualTo("Tidal current");
        await Assert.That(Covers(page)).IsEqualTo((RangeScaleCover.ForecastBar, true));
        await Assert.That(page.Settings.TidalCurrentVisible).IsTrue();

        await page.ToggleLayerAsync("Weather", "Tidal current", false);
        await page.Until(() => !Bar(page));
        await Assert.That(Covers(page)).IsEqualTo((RangeScaleCover.ForecastBar, false));
        await Assert.That(page.Told).IsEmpty();
    }

    [Test]
    [Arguments(HttpStatusCode.NotFound, 1)]
    [Arguments(HttpStatusCode.ServiceUnavailable, 0)]
    public async Task Without_Its_Plugin_The_Switch_Names_It_Once(HttpStatusCode status, int told)
    {
        await using var page = await OpenWithCurrentsAsync(status);

        await page.ToggleLayerAsync("Weather", "Tidal current", true);
        await page.Until(() => page.Cut.FindAll(".forecast-bar-problem").Count == 1);
        await Assert.That(page.Told.Count(t => t.Contains("signalk-tidal-currents plugin v0.4.0+", StringComparison.Ordinal))).IsEqualTo(told);

        // That toast is gone by then, and no retry brings another.
        await page.Cut.InvokeAsync(() => page.Time.Advance(TimeSpan.FromMinutes(20)));
        // Nor does a link that goes and comes.
        foreach (bool up in new[] { false, true })
        {
            await page.Cut.InvokeAsync(() =>
            {
                if (up) page.Signalk.MarkConnectionOpened();
                else page.Signalk.MarkConnectionClosed();
                page.Signalk.RaiseConnectionChanged();
            });
        }
        await page.Cut.InvokeAsync(() => page.Time.Advance(TimeSpan.FromMinutes(1)));
        await Assert.That(page.Told).IsEmpty();
    }

    [Test]
    [Arguments(HttpStatusCode.InternalServerError)]
    [Arguments(HttpStatusCode.Unauthorized)]
    public async Task A_Failure_That_Says_Nothing_Of_The_Plugin_Leaves_Its_Name_For_Later(HttpStatusCode first)
    {
        await using var page = await OpenWithCurrentsAsync(first);
        await page.ToggleLayerAsync("Weather", "Tidal current", true);
        await page.Until(() => page.Cut.FindAll(".forecast-bar-problem").Count == 1);
        await Assert.That(page.Told.Any(t => t.Contains("signalk-tidal-currents", StringComparison.Ordinal))).IsFalse();

        AnswerCurrents(page, HttpStatusCode.NotFound);
        await page.Cut.InvokeAsync(page.Signalk.RaiseConnectionChanged);
        await page.Until(() => page.Told.Any(t => t.Contains("signalk-tidal-currents plugin v0.4.0+", StringComparison.Ordinal)));
    }

    [Test]
    public async Task A_Visit_With_The_Current_On_Says_In_The_Bar_Alone_That_The_Plugin_Is_Gone()
    {
        await using var page = await OpenWithCurrentsAsync(HttpStatusCode.NotFound, on: true);
        await page.Until(() => page.Cut.FindAll(".forecast-bar-problem").Count == 1);
        await Assert.That(page.Told).IsEmpty();
    }

    [Test]
    public async Task The_Forecast_Along_The_Route_Is_On_Its_Waypoints_While_Switched_On_And_On_The_Card()
    {
        await using var page = await OpenAsync(render: false);
        page.Settings.BigType = true;
        page.Routes.CoordsByHref["/resources/routes/r1"] = [[8, 47], [8, 47.1], [8, 47.2]];
        await page.RenderAsync();
        await page.ReceiveAsync("vessels.self",
            ("navigation.position", """{"latitude":46.9,"longitude":8}"""),
            ("navigation.speedOverGround", "3"),
            ("navigation.course.activeRoute", """{"href":"/resources/routes/r1","pointIndex":0,"pointTotal":3,"reverse":false}"""),
            ("navigation.course.nextPoint.position", """{"latitude":47,"longitude":8}"""));
        await Assert.That(page.Cut.FindAll(".route-wx, .hud-route-forecast")).IsEmpty();
        var forecasts = page.Cut.Services.GetRequiredService<RouteForecastService>();

        await page.Cut.InvokeAsync(() => forecasts.TickAsync(mayFetch: true, default));

        await page.Until(() => Labelled() == 3);
        await Assert.That(page.Cut.Markup).Contains(RouteForecast.NextWaypointLine(forecasts.Legs[0])!);

        // The next visit has it from the start.
        await page.LeaveAsync();
        int labellings = page.Calls["SetActiveRouteWaypointLabels"];
        await page.OpenAsync();
        await page.ReadyAsync();
        await page.Until(() => page.Calls["SetActiveRouteWaypointLabels"] > labellings && Labelled() == 3);

        await page.ToggleLayerAsync("Weather", "Forecast on route waypoints", false);
        await page.Until(() => Labelled() == 0);

        int Labelled() => page.LastCall("SetActiveRouteWaypointLabels") is [System.Collections.ICollection labels, ..] ? labels.Cast<object?>().Count(l => l is not null) : 0;
    }
}
