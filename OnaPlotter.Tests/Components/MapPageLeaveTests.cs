using System.Net;
using Bunit;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The helm leaves the Map page while a server still owes it an
/// answer: what comes back then draws nothing, tells nothing and ends nothing.
/// An open edit is in MapPageEditTests, the anchor in
/// MapPageAnchorTests.</summary>
public class MapPageLeaveTests
{
    private const string Fix = """{"latitude":47,"longitude":8}""";

    [Test]
    [Arguments("the chart list")]
    [Arguments("the radars")]
    [Arguments("the active route")]
    [Arguments("the rain radar")]
    [Arguments("the wind forecast")]
    [Arguments("the marine services")]
    [Arguments("the engine")]
    public async Task An_Answer_After_The_Helm_Left_Changes_Nothing(string owed)
    {
        // Completed on the test's thread: SetResult returns once the answer is
        // with the page's dispatcher.
        var answer = new TaskCompletionSource();
        bool asked = false;
        await using var page = new MapPageFixture();
        page.Weather.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo");
        await page.Settings.SetMapViewAsync(47, 8, 14);
        // Each is an answer that a page still there would draw or tell of.
        (string Address, string? Json)? http = owed switch
        {
            // Too old for the overlay.
            "the radars" => ("/radars", """{"version":"3.3.0","radars":{"r1":{"name":"HALO"}}}"""),
            "the rain radar" => (new Uri(RainRadarSource.IndexUrl).AbsolutePath, null),
            "the wind forecast" => ("/forecasts/point", null),
            "the marine services" => ("/api/interpreter",
                """{"elements":[{"type":"node","id":1,"lat":47,"lon":8,"tags":{"amenity":"fuel","boat":"yes"}}]}"""),
            _ => null,
        };
        page.Answer = request => http is { } h && request.RequestUri!.AbsolutePath.EndsWith(h.Address) ? AnswerAsync(h.Json) : null;
        if (owed == "the chart list")
            page.ChartsHook = async () => { await OweAsync(); return [.. BuiltInCharts.All]; };
        if (owed == "the active route")
        {
            page.Routes.GeometryHook = OweAsync;
            page.Routes.CoordsByHref["/resources/routes/elsewhere"] = [[47, 8], [47.1, 8]];
        }
        if (owed == "the engine") page.EngineGate = OweAsync();
        if (owed == "the marine services") await page.Settings.SetMarinePoiAsync(MarinePoiCategory.Fuel, true);

        await page.OpenAsync();
        if (owed is "the chart list") await page.Until(() => page.Calls.ContainsKey("SetFollow"));
        else if (owed is not "the engine")
        {
            await page.ReadyAsync();
            page.Bridge.Settle(100);
            await page.ReceiveAsync("vessels.self", ("navigation.position", Fix),
                ("navigation.course.activeRoute", """{"href":"/resources/routes/elsewhere","pointIndex":0,"pointTotal":2,"reverse":false}"""));
            if (owed is "the rain radar") await page.ToggleLayerAsync("Weather", "Rain radar", true);
            if (owed is "the wind forecast") await page.ToggleLayerAsync("Weather", "Wind forecast", true);
        }
        await page.Until(() =>
        {
            if (!asked) page.Time.Advance(TimeSpan.FromSeconds(1));
            return asked;
        });
        await page.LeaveAsync();
        int drawn = page.Log.Count;
        var told = page.Told.ToList();

        answer.SetResult();
        // What waits for the answer goes on in the dispatcher's next turn, and
        // what waits for that in the one after: more turns than there are waits.
        for (int turn = 0; turn < 10; turn++) await page.Cut.InvokeAsync(() => { });
        page.Time.Advance(TimeSpan.FromSeconds(5));

        await Assert.That(page.Log.Count).IsEqualTo(drawn);
        await Assert.That(page.Told).IsEquivalentTo(told);

        async Task OweAsync()
        {
            asked = true;
            await answer.Task.ConfigureAwait(false);
        }

        async Task<HttpResponseMessage> AnswerAsync(string? json)
        {
            await OweAsync().ConfigureAwait(false);
            return json is null ? new(HttpStatusCode.ServiceUnavailable) : new() { Content = new StringContent(json) };
        }
    }
}
