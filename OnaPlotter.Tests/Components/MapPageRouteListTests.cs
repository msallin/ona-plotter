using System.Text.Json;
using System.Text.Json.Nodes;
using Bunit;
using Microsoft.JSInterop;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The list of a route's points on the Map page and the starts from it, when
/// the route is gone, changes or cannot be read, and what the list says of a
/// long or a slow passage.
/// </summary>
public class MapPageRouteListTests
{
    private const string Card = ".route-points-card";

    private static JsonNode Route(params (double Lat, double Lon)[] points)
    {
        var coords = new JsonArray([.. points.Select(p => (JsonNode)new JsonArray(p.Lon, p.Lat))]);
        var node = JsonNode.Parse("""{"name":"Passage","feature":{"type":"Feature","properties":{},"geometry":{"type":"LineString"}}}""")!;
        node["feature"]!["geometry"]!["coordinates"] = coords;
        return node;
    }

    /// <summary>The page on a server with route "r1" along 8 E.</summary>
    private static MapPageFixture NewPage(params (double Lat, double Lon)[] points)
    {
        var page = new MapPageFixture(keepsResources: true);
        page.Settings.EnabledRouteIds = new HashSet<string> { "r1" };
        page.Kept("routes").Server["r1"] = Route(points.Length > 0 ? points : [(47.0, 8), (47.1, 8), (47.2, 8)]);
        return page;
    }

    private static Task FollowAsync(MapPageFixture page, double nextLat, int index = 1) => page.ReceiveAsync("vessels.self",
        ("navigation.course.activeRoute",
            $$"""{"href":"/resources/routes/r1","name":"Passage","pointIndex":{{index}},"pointTotal":3,"reverse":false}"""),
        ("navigation.course.nextPoint.position",
            $$"""{"latitude":{{nextLat.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"longitude":8}"""));

    private static Task SailAsync(MapPageFixture page, string latitude, string speedMs) => page.ReceiveAsync("vessels.self",
        ("navigation.position", $$"""{"latitude":{{latitude}},"longitude":8}"""),
        ("navigation.speedOverGround", speedMs));

    private static Task ListAsync(MapPageFixture page, string id = "r1") =>
        page.Cut.InvokeAsync(() => page.Cut.Instance.ShowRoutePoints(id));

    private static string Sheet(MapPageFixture page) => page.Cut.Find(Card).TextContent;

    private static Task ChooseAsync(MapPageFixture page, int number) => page.Cut.InvokeAsync(() =>
        page.Cut.FindAll("button.route-point-row")
            .Single(r => r.QuerySelector(".route-point-number")!.TextContent == $"{number}").ClickAsync(new()));

    [Test]
    public async Task A_Route_That_Is_Gone_Is_Neither_Started_Nor_Listed()
    {
        await using var page = await NewPage().RenderAsync();

        await page.Cut.InvokeAsync(() => page.Cut.Instance.NavigateRouteById("gone"));
        await Assert.That(page.Told).Contains("Route not found");
        await Assert.That(page.Cut.Instance.IsTemporaryRoute("gone")).IsFalse();

        await ListAsync(page, "gone");
        await Assert.That(Sheet(page)).Contains("The route cannot be read right now.").And.Contains("Route points");
        await page.ReceiveAsync("vessels.self", ("navigation.speedOverGround", "1"));
        await page.Until(() => page.Cut.FindAll(Card).Count == 0);
    }

    [Test]
    public async Task The_Active_Route_Cannot_Be_Listed_Before_The_Chart_Is_There()
    {
        await using var page = NewPage();
        page.EngineGate = new TaskCompletionSource().Task;
        await page.OpenAsync();
        await FollowAsync(page, 47.1);

        await ListAsync(page);

        await Assert.That(Sheet(page)).Contains("The route cannot be read right now.");
    }

    [Test]
    public async Task The_List_Follows_A_Saved_Route_As_Another_Client_Changes_It_And_Says_When_It_Cannot_Be_Read()
    {
        await using var page = await NewPage().RenderAsync();
        await ListAsync(page);
        await ChooseAsync(page, 2);
        Task ChangeAsync(JsonNode route) => page.Cut.InvokeAsync(() =>
            page.Resources.HandleResourceDelta("routes", "r1", JsonSerializer.SerializeToElement(route)));

        await ChangeAsync(Route((47.0, 8), (47.1, 8), (47.2, 8), (47.3, 8)));
        await page.Until(() => page.Cut.FindAll("button.route-point-row").Count == 4);
        await Assert.That(Sheet(page)).Contains("Choose a waypoint");

        var broken = Route((47.0, 8), (47.1, 8));
        broken["feature"]!["geometry"]!["coordinates"]![1] = null;
        await ChangeAsync(broken);

        await page.Until(() => Sheet(page).Contains("The route cannot be read right now."));
        await Assert.That(page.Cut.FindAll($"{Card} .route-points-hint")).IsEmpty();
    }

    [Test]
    public async Task The_List_Of_A_Saved_Route_Goes_When_That_Route_Is_Started()
    {
        await using var page = await NewPage().RenderAsync();
        await ListAsync(page);
        await Assert.That(page.Cut.FindAll(".route-point-mark-nearest")).IsEmpty();

        await FollowAsync(page, 47.1);

        await page.Until(() => page.Cut.FindAll(Card).Count == 0);
    }

    [Test]
    public async Task The_Popup_Of_A_Waypoint_Tells_How_Far_It_Is_On_The_Active_Route_Only()
    {
        await using var page = await NewPage().RenderAsync();
        await Assert.That(page.Cut.Instance.ProgressTo("r1", 1).Meters).IsNull();
        await page.ReceiveAsync("vessels.self", ("navigation.position", """{"latitude":47.05,"longitude":8}"""));
        await FollowAsync(page, 47.1);
        await page.Until(() => page.Cut.Instance.ProgressTo("r1", 1).Meters is not null);
        await Assert.That(page.Cut.Instance.ProgressTo("r1", 1).Seconds).IsNull();
        await SailAsync(page, "47.05", "3");
        await Assert.That(page.Cut.Instance.ProgressTo("r1", 1).Seconds).IsNotNull();

        var (near, far) = (page.Cut.Instance.ProgressTo("r1", 1), page.Cut.Instance.ProgressTo("r1", 2));
        await Assert.That(far.Meters!.Value).IsGreaterThan(near.Meters!.Value);
        await Assert.That(page.Cut.Instance.ProgressTo("other", 1).Meters).IsNull();
    }

    [Test]
    public async Task A_Route_Deleted_Under_A_Pressed_Waypoint_Is_Named_By_Its_Id()
    {
        await using var page = await NewPage().RenderAsync();
        var route = page.Resources.GetRoute("r1")!;
        await page.Cut.InvokeAsync(() =>
            page.Resources.HandleResourceDelta("routes", "r1", JsonDocument.Parse("null").RootElement));
        page.Kept("routes").Server.Remove("r1");
        await page.ReceiveAsync("vessels.self",
            ("navigation.course.nextPoint.position", """{"latitude":50,"longitude":8}"""));
        page.Confirmations.AutoConfirm = false;

        await page.Cut.InvokeAsync(() => page.Cut.Instance.StartRouteAt(new(route, 0)));

        await Assert.That(page.Confirmations.LastMessage).IsEqualTo("Replace the active course with 'r1'?");
    }

    [Test]
    public async Task A_Chart_That_Cannot_Draw_The_Started_Route_Is_Told()
    {
        await using var page = NewPage();
        await page.RenderAsync();
        page.Answer = request =>
        {
            if (!request.RequestUri!.AbsolutePath.Contains("/course")) return null;
            if (request.Method == HttpMethod.Put)
            {
                page.Signalk.Data.ApplyString(SkPaths.Navigation.Course.ActiveRouteHref, "/resources/routes/r1");
                page.Signalk.Data.Apply(SkPaths.Navigation.Course.ActiveRoutePointIndex, 0);
                page.Signalk.Data.ApplyCourseNextPointPosition(47.0, 8.0);
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}") });
        };
        page.Fail("SetActiveRoute");

        await page.Cut.InvokeAsync(() => page.Cut.Instance.NavigateRouteById("r1"));

        await Assert.That(string.Join('|', page.Told)).Contains("Navigate failed");
    }

    [Test]
    public async Task An_End_At_A_Waypoint_That_Breaks_Down_Is_Told_And_Does_Not_End_The_App()
    {
        await using var page = await NewPage().RenderAsync();
        await Assert.That(page.Cut.Instance.ProgressTo("r1", 1).Meters).IsNull();
        await SailAsync(page, "47.05", "3");
        await FollowAsync(page, 47.1);
        await ListAsync(page);
        await ChooseAsync(page, 2);
        page.Answer = _ => throw new NotSupportedException("no such thing");

        await page.ClickAsync("Follow the route no further than this waypoint", Card);

        await Assert.That(page.Told).Contains("End route at WP 2 failed");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_List_The_Browser_Cannot_Scroll_Stays_As_It_Is(bool isDisconnected)
    {
        await using var page = NewPage();
        var reveal = page.JSInterop.SetupVoid("revealInElement", _ => true);
        reveal.SetException<Exception>(isDisconnected ? new JSDisconnectedException("gone") : new JSException("not loaded"));
        await page.RenderAsync();
        await ListAsync(page);

        await ChooseAsync(page, 2);

        await page.Until(() => reveal.Invocations.Count == 1);
        await Assert.That(page.Cut.FindAll($"{Card} .route-points-foot button.map-btn-main")).Count().IsEqualTo(1);
    }

    /// <summary>Its distances have four digits, or its hours three.</summary>
    [Test]
    [Arguments(47.0, 64.0, "3", true)]
    [Arguments(47.0, 47.2, null, false)]
    [Arguments(47.0, 49.0, "0.3", true)]
    [Arguments(47.0, 47.2, "3", false)]
    public async Task A_Long_Passage_Has_The_Wider_List(double first, double last, string? speedMs, bool isWide)
    {
        await using var page = await NewPage((first, 8), (last, 8)).RenderAsync();
        if (speedMs is not null) await SailAsync(page, "47.0", speedMs);
        await FollowAsync(page, last);

        await ListAsync(page);

        await Assert.That(page.Cut.Find(Card).ClassList.Contains("route-points-long")).IsEqualTo(isWide);
    }

    [Test]
    public async Task A_Waypoint_Seconds_Away_Is_Under_A_Minute_And_A_Boat_That_Drifts_Has_No_Times()
    {
        await using var page = await NewPage().RenderAsync();
        await SailAsync(page, "47.0999", "3");
        await FollowAsync(page, 47.1);
        await ListAsync(page);
        await Assert.That(Sheet(page)).Contains("<1m");

        await SailAsync(page, "47.0999", "0.1");

        page.Time.Advance(TimeSpan.FromSeconds(40));
        await SailAsync(page, "47.0999", "0.1");
        await page.Until(() => Sheet(page).Contains("Too slow to tell the times"));
        await Assert.That(Sheet(page)).Contains("--");
    }
}
