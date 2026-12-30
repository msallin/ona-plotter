using System.Net;
using System.Text.Json.Nodes;
using Bunit;
using OnaPlotter.Tests.Services.Resources;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The helm makes another waypoint of the active route the next one: from the
/// chart's menu, by a tap on it and with the arrows of the route card. The
/// server is told only what the helm chose, on the route as the helm saw it.
/// What a press or a tap lands on is in ActiveRouteWaypointHitTests and
/// RouteLayerTests, when the server is asked first in RouteLegTests.
/// </summary>
public class MapPageNextWaypointTests
{
    /// <summary>The waypoints made next, as the server counts them.</summary>
    private readonly List<int> _made = [];

    private int _index;
    private bool _reverse;

    private string Course => $$"""{"href":"/resources/routes/r1","name":"Passage","pointIndex":{{_index}},"pointTotal":3,"reverse":{{(_reverse ? "true" : "false")}}}""";

    /// <summary>The page on the way to the first waypoint of a route
    /// along 8 E: 47.0, 47.1 and 47.2 N.</summary>
    private async Task<MapPageFixture> SailAsync(bool reverse = false)
    {
        _reverse = reverse;
        var page = new MapPageFixture(keepsResources: true);
        page.Settings.BigType = true;
        page.Kept("routes").Server["r1"] = JsonNode.Parse("""
            {"name":"Passage","feature":{"type":"Feature","properties":{},
             "geometry":{"type":"LineString","coordinates":[[8,47],[8,47.1],[8,47.2]]} } }
            """)!;
        page.Answer = request => request switch
        {
            { Method.Method: "PUT" } when request.RequestUri!.AbsolutePath.EndsWith("/activeRoute/pointIndex") => MakeNext(request),
            { Method.Method: "GET" } when request.RequestUri!.AbsolutePath.EndsWith("/navigation/course") =>
                Task.FromResult(Ok($$"""{"activeRoute":{{Course}}}""")),
            _ => null,
        };
        await page.RenderAsync();
        await TellAsync(page);
        await page.Until(() => page.Calls.ContainsKey("SetActiveRoute"));
        return page;

        async Task<HttpResponseMessage> MakeNext(HttpRequestMessage request)
        {
            _index = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!["value"]!.GetValue<int>();
            _made.Add(_index);
            return Ok("{}");
        }
    }

    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    /// <summary>The server tells of the course as it is now.</summary>
    private Task TellAsync(MapPageFixture page)
    {
        string next = (_reverse ? 2 - _index : _index) switch { 0 => "47", 1 => "47.1", _ => "47.2" };
        return page.ReceiveAsync("vessels.self",
            ("navigation.position", """{"latitude":46.9,"longitude":8}"""),
            ("navigation.course.activeRoute", Course),
            ("navigation.course.nextPoint.position", $$"""{"latitude":{{next}},"longitude":8}"""));
    }

    private void TurnRound() => _reverse = true;

    private void MoveOn() => _index = 1;

    /// <summary>What the menu of a press at <paramref name="lat"/> N 8 E
    /// offers to make next; null for nothing.</summary>
    private static async Task<string?> OfferedAt(MapPageFixture page, double lat)
    {
        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnMapContextMenu(lat, 8, 100, 100, 768, 10));
        return page.Cut.FindAll(".ctx-menu-item").Select(i => i.TextContent.Trim()).SingleOrDefault(t => t.StartsWith("Make WP"));
    }

    private static string Progress(MapPageFixture page) => page.Cut.Find(".hud-card-progress").TextContent;

    [Test]
    public async Task The_Menu_Makes_The_Pressed_Waypoint_Next_Without_A_Question_And_Undo_Goes_Back()
    {
        await using var page = await SailAsync();
        await Assert.That(await OfferedAt(page, 47.05)).IsNull();
        await Assert.That(await OfferedAt(page, 47.2)).IsEqualTo("Make WP 3 next");

        await page.ClickAsync("Make WP 3 next");

        await Assert.That(_made).IsEquivalentTo([2]);
        await Assert.That(page.Confirmations.CallCount).IsEqualTo(0);
        await TellAsync(page);
        var toast = page.Toasts.Active.Single(t => t.Message == "Skipped to WP 3");
        await page.Cut.InvokeAsync(() => toast.Action!());
        await Assert.That(_made).IsEquivalentTo([2, 0], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Tap_On_A_Waypoint_Asks_First(bool confirmed)
    {
        await using var page = await SailAsync();
        page.Confirmations.AutoConfirm = confirmed;

        await page.Cut.InvokeAsync(() => page.Cut.Instance.JumpToRouteWaypoint("r1", 2));

        await Assert.That(page.Confirmations.LastMessage).IsEqualTo("Skip to waypoint 3 of 'Passage'?");
        await Assert.That(_made).IsEquivalentTo(confirmed ? [2] : Array.Empty<int>());
    }

    [Test]
    public async Task A_Route_Turned_Round_While_The_Skip_Is_Asked_About_Is_Left_Alone()
    {
        await using var page = await SailAsync();
        page.Confirmations.WhileAsked = TurnRound;

        await page.Cut.InvokeAsync(() => page.Cut.Instance.JumpToRouteWaypoint("r1", 2));

        await Assert.That(page.Told).Contains(m => m.StartsWith("Skip to WP 3 failed: the course has changed"));
        await Assert.That(_made).IsEmpty();
    }

    [Test]
    public async Task The_Arrows_Of_The_Route_Card_Step_One_Waypoint_And_Stop_At_The_Ends()
    {
        await using var page = await SailAsync();
        await Assert.That(Disabled("Previous waypoint")).IsTrue();

        await StepAsync("Next waypoint", "WP 2 of 3");
        await Assert.That(Disabled("Previous waypoint")).IsFalse();
        await StepAsync("Next waypoint", "WP 3 of 3");
        await Assert.That(Disabled("Next waypoint")).IsTrue();
        await StepAsync("Previous waypoint", "WP 2 of 3");

        await Assert.That(_made).IsEquivalentTo([1, 2, 1], CollectionOrdering.Matching);

        bool Disabled(string arrow) => page.Cut.Find($"button[aria-label='{arrow}']").HasAttribute("disabled");

        async Task StepAsync(string arrow, string shown)
        {
            await page.ClickElementAsync($"button[aria-label='{arrow}']");
            await TellAsync(page);
            await page.Until(() => Progress(page) == shown);
        }
    }

    [Test]
    public async Task A_Route_Followed_In_Reverse_Counts_From_Its_End()
    {
        await using var page = await SailAsync(reverse: true);
        await Assert.That(Progress(page)).IsEqualTo("WP 1 of 3");
        // The last stored point is the next one, the first the destination.
        await Assert.That(await OfferedAt(page, 47.2)).IsNull();
        await Assert.That(await OfferedAt(page, 47.0)).IsEqualTo("Make WP 3 next");

        await page.ClickAsync("Make WP 3 next");
        await Assert.That(_made).IsEquivalentTo([2]);
        await TellAsync(page);
        await page.Until(() => Progress(page) == "WP 3 of 3");

        await Assert.That(await OfferedAt(page, 47.0)).IsNull();
        await Assert.That(await OfferedAt(page, 47.1)).IsEqualTo("Make WP 2 next");
        await page.ClickAsync("Make WP 2 next");
        await Assert.That(_made).IsEquivalentTo([2, 1], CollectionOrdering.Matching);
        await Assert.That(page.Told).Contains("Back to WP 2");
    }

    // The card shows the course of the last data tick, and the server has moved
    // on since.
    [Test]
    [Arguments("Next waypoint", """{"href":"/resources/routes/r1","pointIndex":2,"pointTotal":3,"reverse":false}""")]
    [Arguments("Previous waypoint", """{"href":"/resources/routes/r1","pointIndex":0,"pointTotal":3,"reverse":false}""")]
    [Arguments("Next waypoint", """{"href":"/resources/routes/r2","pointIndex":1,"pointTotal":null,"reverse":false}""")]
    [Arguments("Next waypoint", "null")]
    public async Task An_Arrow_Of_A_Card_That_Is_Behind_Makes_No_Waypoint_Next_That_Is_Not_There(string arrow, string course)
    {
        await using var page = await SailAsync();
        MoveOn();
        await TellAsync(page);
        await page.Until(() => Progress(page) == "WP 2 of 3");
        await page.SendAsync("vessels.self", ("navigation.speedOverGround", "3"));
        await page.SendAsync("vessels.self", ("navigation.course.activeRoute", course));

        await page.ClickElementAsync($"button[aria-label='{arrow}']");

        await Assert.That(_made).IsEmpty();
        await Assert.That(page.Told).IsEmpty();
    }
}
