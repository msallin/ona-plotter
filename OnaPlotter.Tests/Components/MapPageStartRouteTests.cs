using System.Text.Json.Nodes;
using Bunit;
using OnaPlotter.Tests.Services.Routes;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The helm starts a saved route somewhere along it: at the waypoint pressed on
/// the chart, or where the boat would join it. The requests themselves are in
/// RouteStartTests, which waypoint is the nearest in RouteProgressTests.
/// </summary>
public class MapPageStartRouteTests
{
    private readonly CourseServer _course = new();

    /// <summary>The page with a route along 8 E on the chart, 47.0, 47.1 and
    /// 47.2 N, and the boat near its second waypoint.</summary>
    private async Task<MapPageFixture> OpenAsync(string? followed = null)
    {
        var page = new MapPageFixture(keepsResources: true);
        page.Settings.EnabledRouteIds = new HashSet<string> { "r1" };
        _course.Store("r1", 47.0, 47.1, 47.2);
        _course.Store("other", 50, 51);
        foreach (var (id, route) in _course.Routes) page.Kept("routes").Server[id] = route.DeepClone();
        if (followed is not null) _course.Follow(followed, 0);
        page.Answer = r => r.RequestUri!.AbsolutePath.Contains("/navigation/course") ? _course.Http.SendAsync(Copy(r)) : null;
        await page.RenderAsync();
        await page.ReceiveAsync("vessels.self",
            ("navigation.position", """{"latitude":47.09,"longitude":8.01}"""),
            ("navigation.course.activeRoute", followed is null ? "null"
                : $$"""{"href":"/resources/routes/{{followed}}","name":"Passage","pointIndex":0,"pointTotal":2,"reverse":false}"""),
            ("navigation.course.nextPoint.position", followed is null ? "null" : """{"latitude":50,"longitude":8}"""));
        return page;

        static HttpRequestMessage Copy(HttpRequestMessage r) => new(r.Method, r.RequestUri) { Content = r.Content };
    }

    private static async Task<IReadOnlyList<string>> MenuAt(MapPageFixture page, double lat)
    {
        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnMapContextMenu(lat, 8, 100, 100, 768, 10));
        return [.. page.Cut.FindAll(".ctx-menu-item").Select(i => i.TextContent.Trim())];
    }

    [Test]
    public async Task The_Menu_Starts_The_Route_At_The_Pressed_Waypoint()
    {
        await using var page = await OpenAsync();
        await Assert.That(await MenuAt(page, 47.05)).DoesNotContain(i => i.StartsWith("Start route"));
        await MenuAt(page, 47.2);

        await page.ClickAsync("Start route here (WP 3)");

        await Assert.That(_course.Changes).IsEquivalentTo(["PUT activeRoute r1 2", "PUT restart"], CollectionOrdering.Matching);
        await Assert.That(page.Told).Contains("Navigating route 'Route r1' from WP 3");
        await Assert.That(page.Cut.FindAll(".map-context-menu")).IsEmpty();
    }

    [Test]
    public async Task The_Boat_Joins_The_Route_At_The_Nearest_Leg()
    {
        await using var page = await OpenAsync();
        await Assert.That(page.Cut.Instance.NearestRouteWaypoint("r1")).IsEqualTo(1);
        await Assert.That(page.Cut.Instance.NearestRouteWaypoint("gone")).IsNull();

        // The GPS falls silent.
        page.Time.Advance(TimeSpan.FromMinutes(1));
        await page.Until(() => page.Cut.Instance.NearestRouteWaypoint("r1") is null);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Another_Active_Route_Is_Replaced_Only_After_A_Question(bool confirmed)
    {
        await using var page = await OpenAsync(followed: "other");
        page.Confirmations.AutoConfirm = confirmed;

        await page.Cut.InvokeAsync(() => page.Cut.Instance.StartRouteAt("r1", 1));

        await Assert.That(page.Confirmations.LastMessage).IsEqualTo("Replace active course 'Passage' with 'Route r1'?");
        await Assert.That(_course.ActiveId).IsEqualTo(confirmed ? "r1" : "other");
    }

    [Test]
    public async Task A_Route_Changed_While_The_Helm_Was_Asked_Is_Not_Started_At_That_Number()
    {
        await using var page = await OpenAsync(followed: "other");
        // Another plotter takes the first waypoint out: WP 2 is another place now.
        page.Confirmations.WhileAsked = () => page.Resources.HandleResourceDelta("routes", "r1", System.Text.Json.JsonDocument.Parse(
            """{"name":"Route r1","feature":{"type":"Feature","properties":{},"geometry":{"type":"LineString","coordinates":[[8,47.1],[8,47.2]]}}}""").RootElement);

        await page.Cut.InvokeAsync(() => page.Cut.Instance.StartRouteAt("r1", 1));

        await Assert.That(page.Told).Contains(m => m.StartsWith("Start route failed: 'Route r1' was changed"));
        await Assert.That(_course.ActiveId).IsEqualTo("other");
    }
}
