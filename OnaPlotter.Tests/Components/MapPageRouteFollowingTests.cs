using System.Text.Json.Nodes;
using Bunit;
using OnaPlotter.Tests.Services.Routes;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The helm follows a route: starts it somewhere along it, at the waypoint
/// pressed on the chart or where the boat would join it, and reads in the list
/// of its points how far and how long it is to each. The requests themselves are
/// in RouteStartTests, which waypoint is the nearest in RouteProgressTests, the
/// figures of the list in RoutePointProgressTests.
/// </summary>
public class MapPageRouteFollowingTests
{
    private readonly CourseServer _course = new() { Boat = (47.09, 8.01) };

    /// <summary>The page with a route along 8 E on the chart, 47.0, 47.1 and
    /// 47.2 N, and the boat near its second waypoint.</summary>
    private async Task<MapPageFixture> OpenAsync(string? followed = null, int index = 0, bool reverse = false)
    {
        var page = new MapPageFixture(keepsResources: true);
        page.Settings.EnabledRouteIds = new HashSet<string> { "r1" };
        _course.Store("r1", 47.0, 47.1, 47.2);
        _course.Store("other", 50, 51);
        foreach (var (id, route) in _course.Routes) page.Kept("routes").Server[id] = route.DeepClone();
        if (followed is not null) _course.Follow(followed, index, reverse);
        page.Answer = r => r.RequestUri!.AbsolutePath.Contains("/navigation/course") ? _course.Http.SendAsync(Copy(r)) : null;
        await page.RenderAsync();
        await page.ReceiveAsync("vessels.self",
            ("navigation.position", """{"latitude":47.09,"longitude":8.01}"""),
            ("navigation.speedOverGround", "3.0867"));
        await TellCourseAsync(page);
        return page;

        static HttpRequestMessage Copy(HttpRequestMessage r) => new(r.Method, r.RequestUri) { Content = r.Content };
    }

    /// <summary>The stream tells of the course as the server has it.</summary>
    private Task TellCourseAsync(MapPageFixture page) => page.ReceiveAsync("vessels.self",
        ("navigation.course.activeRoute", _course.ActiveId is null ? "null"
            : $$"""{"href":"/resources/routes/{{_course.ActiveId}}","name":"Passage","pointIndex":{{_course.Index}},"pointTotal":3,"reverse":{{(_course.Reverse ? "true" : "false")}}}"""),
        ("navigation.course.nextPoint.position", Json(_course.Next)),
        ("navigation.course.previousPoint.position", Json(_course.Previous)));

    private static string Json((double Lat, double Lon)? at) => at is not { } p ? "null"
        : string.Create(System.Globalization.CultureInfo.InvariantCulture, $$"""{"latitude":{{p.Lat}},"longitude":{{p.Lon}}}""");

    private static async Task<IReadOnlyList<string>> MenuAt(MapPageFixture page, double lat)
    {
        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnMapContextMenu(lat, 8, 100, 100, 768, 10));
        return [.. page.Cut.FindAll(".ctx-menu-item").Select(i => i.TextContent.Trim())];
    }

    [Test]
    public async Task The_Menu_Starts_The_Route_At_The_Pressed_Waypoint()
    {
        await using var page = await OpenAsync();
        await Assert.That(await MenuAt(page, 47.05)).DoesNotContain(i => i.StartsWith("Navigate from"));
        await MenuAt(page, 47.2);

        await page.ClickAsync("Navigate from WP 3");

        await Assert.That(_course.Changes).IsEquivalentTo(["PUT activeRoute r1 2", "PUT restart"], CollectionOrdering.Matching);
        await Assert.That(page.Told).Contains("Navigating route 'Route r1' from WP 3");
        await Assert.That(page.Cut.FindAll(".map-context-menu")).IsEmpty();
        // No course is replaced, so there is nothing to ask.
        await Assert.That(page.Confirmations.CallCount).IsEqualTo(0);
    }

    /// <summary>An autopilot may steer for the line from the waypoint before,
    /// which the boat can be far off.</summary>
    [Test]
    public async Task A_Leg_That_Does_Not_Start_At_The_Boat_Is_A_Warning()
    {
        await using var page = await OpenAsync();
        _course.Before = name => name == "PUT restart" ? new(System.Net.HttpStatusCode.BadRequest) : null;

        await page.Cut.InvokeAsync(() => page.Cut.Instance.StartRouteAt(new(page.Resources.GetRoute("r1")!, 2)));

        var told = page.Toasts.Active.Single(t => t.Message.StartsWith("The leg to WP 3 starts at WP 2"));
        await Assert.That(told.Level).IsEqualTo(OnaPlotter.Models.ToastLevel.Warning);
    }

    /// <summary>The leg began at the boat, and is to begin there again.</summary>
    [Test]
    [Arguments(true, "Navigation restored")]
    [Arguments(false, "The leg to WP 2 starts at WP 1, not at the boat: the server did not start it anew")]
    public async Task The_Undo_Of_A_Stop_Says_Whether_The_Course_Is_As_It_Was(bool restarts, string told)
    {
        await using var page = await OpenAsync(followed: "r1", index: 1);
        _course.Restart();
        await TellCourseAsync(page);
        await page.Cut.InvokeAsync(() => page.Cut.Instance.StopRouteNavigation());
        await TellCourseAsync(page);
        if (!restarts) _course.Before = name => name == "PUT restart" ? new(System.Net.HttpStatusCode.BadRequest) : null;

        await page.Cut.InvokeAsync(() => page.Toasts.Active.Single(t => t.ActionLabel == "Undo").Action!());

        await Assert.That(page.Told.Last()).IsEqualTo(told);
        await Assert.That((_course.ActiveId, _course.Index)).IsEqualTo(("r1", 1));
        await Assert.That(_course.Previous == _course.Boat).IsEqualTo(restarts);
    }

    [Test]
    public async Task The_Boat_Joins_The_Route_At_The_Nearest_Leg()
    {
        await using var page = await OpenAsync();
        await Assert.That(page.Cut.Instance.NearestRouteWaypoint("r1")?.Index).IsEqualTo(1);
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

        await page.Cut.InvokeAsync(() => page.Cut.Instance.StartRouteAt(new(page.Resources.GetRoute("r1")!, 1)));

        await Assert.That(page.Confirmations.LastMessage).IsEqualTo("Replace active course 'Passage' with 'Route r1'?");
        await Assert.That(_course.ActiveId).IsEqualTo(confirmed ? "r1" : "other");
    }

    /// <summary>A course to a point is as much somebody's.</summary>
    [Test]
    public async Task A_Go_To_Is_Replaced_Only_After_A_Question()
    {
        _course.Go((48.0, 8.0));
        await using var page = await OpenAsync();
        page.Confirmations.AutoConfirm = false;

        await page.Cut.InvokeAsync(() => page.Cut.Instance.NavigateRouteById("r1"));

        await Assert.That(page.Confirmations.LastMessage).IsEqualTo("Replace the active course with 'Route r1'?");
        await Assert.That(_course.Next).IsEqualTo((48.0, 8.0));
    }

    [Test]
    public async Task A_Route_Changed_While_The_Helm_Was_Asked_Is_Not_Started_At_That_Number()
    {
        await using var page = await OpenAsync(followed: "other");
        // Another plotter takes the first waypoint out: WP 2 is another place now.
        page.Confirmations.WhileAsked = () => Change(page, 47.1, 47.2);

        await page.Cut.InvokeAsync(() => page.Cut.Instance.StartRouteAt(new(page.Resources.GetRoute("r1")!, 1)));

        await Assert.That(page.Told).Contains(m => m.StartsWith("Navigate failed: the route was changed on another plotter"));
        await Assert.That(_course.ActiveId).IsEqualTo("other");
    }

    /// <summary>What another plotter makes of the route, heard at once, but
    /// before the next data tick.</summary>
    private void Change(MapPageFixture page, params double[] latitudes)
    {
        _course.Store("r1", latitudes);
        page.Kept("routes").Server["r1"] = _course.Routes["r1"].DeepClone();
        page.Resources.HandleResourceDelta("routes", "r1", System.Text.Json.JsonElement.Parse(_course.Routes["r1"].ToJsonString()));
    }

    /// <summary>Turned round, the route has as many points and is as long: the
    /// popup stays as it is.</summary>
    [Test]
    public async Task The_Popups_From_WP_N_Is_The_Waypoint_The_Helm_Saw()
    {
        await using var page = await OpenAsync();
        var shown = page.Cut.Instance.NearestRouteWaypoint("r1")!.Value;
        await page.Cut.InvokeAsync(() => Change(page, 47.2, 47.1, 47.0));

        await page.Cut.InvokeAsync(() => page.Cut.Instance.StartRouteAt(shown));

        await Assert.That(page.Told).Contains("Navigate failed: the route was changed on another plotter, choose the waypoint again");
        await Assert.That(_course.Changes).IsEmpty();
    }

    [Test]
    public async Task The_Undo_Of_Make_Next_Is_Refused_On_A_Changed_Route()
    {
        await using var page = await ListActiveAsync();
        await ChooseAsync(page, 1);
        await page.ClickAsync("Make WP 3 next", within: ".route-points-foot");
        await TellCourseAsync(page);
        // The boat's leg stays, the waypoint before it is another one.
        await page.Cut.InvokeAsync(() => Change(page, 47.0, 46.5, 47.2));

        await page.Cut.InvokeAsync(() => page.Toasts.Active.Single(t => t.ActionLabel == "Undo").Action!());

        await Assert.That(page.Told).Contains(m => m.StartsWith("Undo failed: the route was changed"));
        await Assert.That(_course.Index).IsEqualTo(2);
    }

    /// <summary>The list hears of the change at once; a tap that was faster is
    /// refused.</summary>
    [Test]
    public async Task The_List_Takes_Up_A_Changed_Route_Without_A_Data_Tick()
    {
        await using var page = await ListActiveAsync();
        await ChooseAsync(page, 1);

        await page.Cut.InvokeAsync(() => Change(page, 47.0, 47.1, 47.15, 47.2));

        await page.Until(() => Rows(page).Length == 3);
        await Assert.That(Foot(page)).IsEquivalentTo(["Close"]);
    }

    [Test]
    public async Task The_List_Of_A_Route_That_Is_Deleted_Goes_Without_A_Data_Tick()
    {
        await using var page = await OpenAsync();
        await page.Cut.InvokeAsync(() => page.Cut.Instance.ShowRoutePoints("r1"));

        await page.Cut.InvokeAsync(() => page.Resources.HandleResourceDelta("routes", "r1", System.Text.Json.JsonElement.Parse("null")));

        await page.Until(() => page.Cut.FindAll(".route-points-card").Count == 0);
    }

    /// <summary>The helm was asked about another course than the one there is by
    /// now.</summary>
    [Test]
    public async Task A_Course_Set_While_The_Helm_Was_Asked_Is_Not_Replaced()
    {
        await using var page = await OpenAsync(followed: "other");
        _course.Store("third", 50, 51);
        page.Confirmations.WhileAsked = () =>
        {
            _course.Follow("third", 1);
            page.Signalk.Data.ApplyString(OnaPlotter.Utilities.SkPaths.Navigation.Course.ActiveRouteHref, "/resources/routes/third");
        };

        await page.Cut.InvokeAsync(() => page.Cut.Instance.NavigateRouteById("r1"));

        await Assert.That(page.Told).Contains("Navigate failed: the course has changed, check the next waypoint");
        await Assert.That(_course.ActiveId).IsEqualTo("third");
    }

    // The request looks at the server's course once the helm has answered.
    [Test]
    public async Task A_Route_That_Is_Followed_By_The_Answer_Is_Not_Deleted()
    {
        await using var page = await OpenAsync();
        page.Confirmations.WhileAsked = () => _course.Follow("r1", 1);

        await page.Cut.InvokeAsync(() => page.Cut.Instance.DeleteRouteById("r1", isTemporary: false));

        await Assert.That(page.Told).Contains("Delete route 'Route r1' failed: it is being followed, stop the navigation first");
        await Assert.That(page.Kept("routes").Server.Keys).Contains("r1");
    }

    // --- Ending the active route early (the flow itself: RouteEndFlowTests) ---

    /// <summary>The page's routes are the course's: a copy it stores can be
    /// followed.</summary>
    private void ShareRoutes(MapPageFixture page) =>
        page.Kept("routes").BeforeAnswer = () =>
        {
            foreach (var (id, route) in page.Kept("routes").Server) _course.Routes[id] = route.DeepClone();
        };

    [Test]
    public async Task The_Menu_Ends_The_Route_At_The_Pressed_Waypoint()
    {
        await using var page = await OpenAsync(followed: "r1");
        ShareRoutes(page);
        await page.Until(() => page.Calls.ContainsKey("SetActiveRoute"));
        // The last waypoint is the end anyway; the next one has no leg yet.
        await Assert.That(await MenuAt(page, 47.2)).DoesNotContain(i => i.StartsWith("End route"));
        await Assert.That(await MenuAt(page, 47.0)).DoesNotContain(i => i.StartsWith("End route"));
        await MenuAt(page, 47.1);

        await page.ClickAsync("End route here (WP 2)");

        await Assert.That(_course.ActiveId).IsNotEqualTo("r1");
        await Assert.That(_course.Next).IsEqualTo((47.0, 8.0));
        await Assert.That(page.Told).Contains("The route ends at WP 2 now");
        await page.Until(() => page.Cut.Instance.IsTemporaryRoute(_course.ActiveId!));
        await Assert.That(page.Cut.FindAll(".map-context-menu")).IsEmpty();
    }

    /// <summary>The leg began in the open: that place is in the shortened route
    /// in the waypoint's stead, and from any waypoint before it the route leads on
    /// through it. The stored route has them all.</summary>
    [Test]
    [Arguments("button", 1)]
    [Arguments("list", 1)]
    [Arguments("tap", 1)]
    [Arguments("list", 0)]
    [Arguments("tap", 0)]
    public async Task No_Move_Goes_Back_To_Where_The_Leg_Began_Or_Before(string by, int to)
    {
        await using var page = await OpenAsync(followed: "r1", index: 2);
        ShareRoutes(page);
        _course.Store("r1", 46.9, 47.0, 47.1, 47.2, 47.3);
        _course.Follow("r1", 2);
        _course.Restart();
        page.Kept("routes").Server["r1"] = _course.Routes["r1"].DeepClone();
        await page.Cut.InvokeAsync(() => page.Resources.RefreshAllAsync());
        await TellCourseAsync(page);
        await page.Until(() => page.Calls.ContainsKey("SetActiveRoute"));
        await MenuAt(page, 47.2);
        await page.ClickAsync("End route here (WP 4)");
        await TellCourseAsync(page);
        var before = _course.State;

        switch (by)
        {
            case "button":
                await page.Cut.InvokeAsync(() => page.Cut.FindComponent<OnaPlotter.Components.Map.MapHud>().Instance.OnPrevWaypoint.InvokeAsync());
                break;
            case "list":
                await page.Cut.InvokeAsync(() => page.Cut.Instance.ShowRoutePoints(_course.ActiveId!));
                await page.ClickElementAsync(".route-points-passed");
                await ChooseAsync(page, to);
                await page.ClickAsync($"Make WP {to + 1} next", within: ".route-points-foot");
                break;
            default:
                await page.Cut.InvokeAsync(() => page.Cut.Instance.JumpToRouteWaypoint(_course.ActiveId!, to));
                break;
        }

        await Assert.That(page.Told).Contains(m => m.EndsWith(
            $"failed: this shortened route does not go back to WP {to + 1}. Navigate 'Route r1' from WP {to + 1} instead"));
        await Assert.That(page.Confirmations.LastMessage).IsNull();
        await Assert.That(_course.State).IsEqualTo(before);
    }

    /// <summary>From its popup or from Layers: without it the course is stuck at
    /// its next waypoint.</summary>
    [Test]
    public async Task The_Shortened_Route_Is_Not_Deleted_While_It_Is_Followed()
    {
        await using var page = await OpenAsync(followed: "r1");
        ShareRoutes(page);
        await page.Until(() => page.Calls.ContainsKey("SetActiveRoute"));
        await MenuAt(page, 47.1);
        await page.ClickAsync("End route here (WP 2)");

        await page.Cut.InvokeAsync(() => page.Cut.Instance.DeleteRouteById(_course.ActiveId!, isTemporary: true));

        await Assert.That(page.Told).Contains(m => m.EndsWith("failed: it is being followed, stop the navigation first"));
        await Assert.That(page.Kept("routes").Server.Keys).Contains(_course.ActiveId!);
    }

    [Test]
    public async Task The_List_Ends_The_Route_And_A_Refusal_Is_Told()
    {
        await using var page = await ListActiveAsync();
        page.Kept("routes").Refuse = System.Net.HttpStatusCode.Forbidden;
        await ChooseAsync(page, 1);
        await Assert.That(Foot(page)).IsEquivalentTo(["Make WP 3 next", "Close"]);
        await ChooseAsync(page, 0);

        await page.ClickAsync("End at WP 2", within: ".route-points-foot");

        await Assert.That(page.Told).Contains("End route at WP 2 failed: it needs a login with write access on the server");
        await Assert.That(_course.ActiveId).IsEqualTo("r1");
    }

    [Test]
    public async Task No_Answer_At_All_Is_Told_As_That()
    {
        await using var page = await ListActiveAsync();
        ShareRoutes(page);
        _course.Before = name => name.StartsWith("PUT activeRoute") ? throw new HttpRequestException("no link") : null;
        await ChooseAsync(page, 0);

        await page.ClickAsync("End at WP 2", within: ".route-points-foot");

        await Assert.That(page.Told).Contains(m => m.StartsWith("End route at WP 2: no answer from the server"));
    }

    /// <summary>What a copy is told by is its content: it must be the same
    /// whatever the helm reads, and stay the app's own when that
    /// changes.</summary>
    [Test]
    public async Task A_Copy_Is_The_Same_In_Every_Unit_And_Stays_One_When_The_Units_Change()
    {
        var copies = new List<string>();
        foreach (var choice in new[] { UnitChoice.NauticalMetric, UnitChoice.ImperialUs })
        {
            await using var page = await OpenAsync(followed: "r1", index: 1);
            await page.Cut.InvokeAsync(() => page.Units.Set(choice.Units()!));
            ShareRoutes(page);
            await page.Until(() => page.Calls.ContainsKey("SetActiveRoute"));
            await MenuAt(page, 47.1);
            await page.ClickAsync("End route here (WP 2)");
            string id = _course.ActiveId!;
            copies.Add(_course.Routes[id].ToJsonString());

            await page.Cut.InvokeAsync(() => page.Units.Set(UnitSystem.Metric));
            await Assert.That(page.Cut.Instance.IsTemporaryRoute(id)).IsTrue();
            await Assert.That(_course.Routes[id].ToJsonString()).IsEqualTo(copies[^1]);
        }

        await Assert.That(copies[1]).IsEqualTo(copies[0]);
    }

    // --- The list of a route's points ---

    /// <summary>What the list shows of each point: its number, label and mark,
    /// distance, time and arrival.</summary>
    private static string[][] Rows(MapPageFixture page) =>
        [.. page.Cut.FindAll(".route-points-list .route-point-row").Select(row =>
            row.QuerySelectorAll(":scope > span:not(.route-point-leg), .route-point-name > span")
                .Where(s => !s.ClassList.Contains("route-point-name")).Select(s => s.TextContent.Trim())
                .Where(t => t.Length > 0).ToArray())];

    private static IEnumerable<string> Foot(MapPageFixture page) =>
        page.Cut.FindAll(".route-points-foot button").Select(b => b.TextContent.Trim());

    private static Task ChooseAsync(MapPageFixture page, int row) =>
        page.Cut.InvokeAsync(() => page.Cut.FindAll(".route-points-list .route-point-row")[row].ClickAsync(new()));

    /// <summary>The boat at 47.09 N on the way to the second waypoint, half a
    /// mile on, at 6 knots; the list open.</summary>
    private async Task<MapPageFixture> ListActiveAsync(bool reverse = false)
    {
        var page = await OpenAsync(followed: "r1", index: 1, reverse);
        await page.Until(() => page.Calls.ContainsKey("SetActiveRoute"));
        await page.Cut.InvokeAsync(() => page.Cut.Instance.ShowRoutePoints("r1"));
        return page;
    }

    [Test]
    public async Task The_List_Tells_How_Far_And_How_Long_It_Is_To_Each_Waypoint_Ahead()
    {
        await using var page = await ListActiveAsync();
        string Eta(double minutes) => page.Time.GetLocalNow().AddMinutes(minutes).ToString("HH:mm");

        await Assert.That(page.Cut.Find(".route-points-card h5").TextContent).IsEqualTo("Passage");
        await Assert.That(Rows(page).Select(r => string.Join(' ', r))).IsEquivalentTo(
            [$"2 next 0.73 7m {Eta(7.25)}", $"3 6.73 1h07 {Eta(67.3)}"], CollectionOrdering.Matching);

        await page.ClickElementAsync(".route-points-passed");
        await Assert.That(Rows(page)[0]).IsEquivalentTo(["1"]);

        // A mile on, the figures follow.
        await page.ReceiveAsync("vessels.self", ("navigation.position", """{"latitude":47.095,"longitude":8.0}"""));
        await page.Until(() => Rows(page)[1].Contains("0.30"));
    }

    /// <summary>Both say when the boat is at the next waypoint and at the end,
    /// also when the server and the speed do not agree.</summary>
    [Test]
    public async Task The_List_And_The_Route_Card_Tell_The_Same_Arrivals()
    {
        await using var page = await ListActiveAsync();
        await page.ReceiveAsync("vessels.self",
            ("navigation.course.calcValues.timeToGo", "900"),
            ("navigation.course.calcValues.route.distance", "12400"),
            ("navigation.course.calcValues.route.timeToGo", "4900"));
        string Eta(int seconds) => page.Time.GetLocalNow().AddSeconds(seconds).ToString("HH:mm");

        await page.Until(() => Rows(page)[0][^1] == Eta(900) && Rows(page)[1][^1] == Eta(4900));
        await page.Until(() => page.Cut.Find(".route-total-row").TextContent.Contains("ETA " + Eta(4900)));
        await Assert.That(page.Cut.FindAll(".route-info-item-leg-time").Last().TextContent).Contains(Eta(900));
    }

    /// <summary>The units change while the list is open, without a new
    /// fix.</summary>
    [Test]
    public async Task In_Every_Unit_The_List_And_The_Route_Card_Tell_The_Same()
    {
        await using var page = await ListActiveAsync();
        await page.ReceiveAsync("vessels.self",
            ("navigation.course.calcValues.distance", "8010"),
            ("navigation.course.calcValues.timeToGo", "900"),
            ("navigation.course.calcValues.route.distance", "19130"),
            ("navigation.course.calcValues.route.timeToGo", "4900"));
        await page.Until(() => Rows(page)[0].Contains("4.33"));
        string[] Times() => [.. Rows(page).SelectMany(r => r[^2..])];
        string[] times = Times();

        foreach (var (choice, next, last) in new[]
        {
            (UnitChoice.Metric, "8.01", "19.1"), (UnitChoice.ImperialUs, "4.98", "11.9"), (UnitChoice.NauticalImperialUk, "4.33", "10.3"),
        })
        {
            var units = choice.Units()!;
            await page.Cut.InvokeAsync(() => page.Units.Set(units));

            await page.Until(() => Rows(page)[0].Contains(next));
            string[][] rows = Rows(page);
            await Assert.That(rows[1]).Contains(last);
            await Assert.That(Times()).IsEquivalentTo(times, CollectionOrdering.Matching);
            await Assert.That(page.Cut.Find(".route-points-head").TextContent).Contains("Dist " + units.Distance.Symbol);
            await Assert.That(page.Cut.Find(".route-point-next").GetAttribute("aria-label"))
                .IsEqualTo($"WP 2, next, {next} {units.Distance.Name}, in {rows[0][^2]}, ETA {rows[0][^1]}");
            await page.Until(() => page.Cut.FindAll(".route-info-item .route-value")[0].TextContent == next + units.Distance.Symbol);
            await Assert.That(page.Cut.FindAll(".route-info-item-leg-time").Last().TextContent).Contains(rows[0][^1]);
        }
    }

    [Test]
    public async Task The_List_Says_Why_It_Has_No_Times_Or_Distances()
    {
        await using var page = await ListActiveAsync();
        await page.ReceiveAsync("vessels.self", ("navigation.speedOverGround", "0.1"));
        await page.Until(() => page.Cut.FindAll(".route-points-none").Any(n => n.TextContent.StartsWith("Too slow")));

        page.Time.Advance(TimeSpan.FromMinutes(1));
        await page.Until(() => page.Cut.FindAll(".route-points-none").Any(n => n.TextContent.StartsWith("No live position")));
    }

    [Test]
    public async Task A_Waypoint_Chosen_In_The_List_Becomes_The_Next_One()
    {
        await using var page = await ListActiveAsync();
        // The chart does not move away under what the helm reads.
        await Assert.That(page.Hold.IsHeld).IsTrue();
        await page.ClickAsync("Close", within: ".route-points-foot");
        await Assert.That(page.Hold.IsHeld).IsFalse();
        await MenuAt(page, 47.1);
        await page.ClickAsync("Route points");
        await Assert.That(Foot(page)).IsEquivalentTo(["Close"]);
        await ChooseAsync(page, 1);

        await page.ClickAsync("Make WP 3 next", within: ".route-points-foot");

        await Assert.That(_course.Index).IsEqualTo(2);
        await Assert.That(page.Told).Contains("Skipped to WP 3");
        await Assert.That(page.Cut.FindAll(".route-points-card")).IsEmpty();
    }

    [Test]
    public async Task The_List_Of_A_Route_Followed_In_Reverse_Counts_From_Its_End()
    {
        await using var page = await ListActiveAsync(reverse: true);
        await ChooseAsync(page, 1);

        await page.ClickAsync("Make WP 3 next", within: ".route-points-foot");

        await Assert.That(_course.Next).IsEqualTo((47.0, 8.0));
    }

    [Test]
    public async Task A_Choice_Does_Not_Outlive_The_Points_It_Was_Made_In()
    {
        await using var page = await ListActiveAsync();
        await ChooseAsync(page, 1);

        // Another plotter puts a waypoint in before it.
        await page.Cut.InvokeAsync(() => page.Resources.HandleResourceDelta("routes", "r1", System.Text.Json.JsonDocument.Parse(
            """{"name":"Route r1","feature":{"type":"Feature","properties":{},"geometry":{"type":"LineString","coordinates":[[8,47],[8,47.1],[8,47.15],[8,47.2]]}}}""").RootElement));
        page.PassDataTick();
        await page.ReceiveAsync("vessels.self", ("navigation.position", """{"latitude":47.0901,"longitude":8.01}"""));

        await page.Until(() => Rows(page).Length == 3);
        await Assert.That(Foot(page)).IsEquivalentTo(["Close"]);
    }

    [Test]
    public async Task The_List_Goes_With_The_Route_It_Lists()
    {
        await using var page = await ListActiveAsync();
        _course.Go(((double, double)?)null);

        await TellCourseAsync(page);

        await page.Until(() => page.Cut.FindAll(".route-points-card").Count == 0);
    }

    [Test]
    public async Task A_Saved_Route_Is_Started_From_Its_List_At_The_Nearest_Or_Any_Waypoint()
    {
        await using var page = await OpenAsync();
        await page.Cut.InvokeAsync(() => page.Cut.Instance.ShowRoutePoints("r1"));
        await Assert.That(Rows(page).Select(r => string.Join(' ', r))).IsEquivalentTo(
            ["1 0.00", "2 nearest 6.00", "3 12.0"], CollectionOrdering.Matching);
        await Assert.That(Foot(page)).Contains("Navigate from WP 2");

        await ChooseAsync(page, 2);
        await page.ClickAsync("Navigate from WP 3", within: ".route-points-foot");

        await Assert.That((_course.ActiveId, _course.Index)).IsEqualTo(("r1", 2));
        await Assert.That(page.Cut.FindAll(".route-points-card")).IsEmpty();
    }

    [Test]
    public async Task The_Layers_Panel_Lists_The_Points_Of_A_Route()
    {
        await using var page = await OpenAsync();

        await page.ClickInLayersAsync("Routes", "Route r1", "List the points, and navigate from any of them");

        await page.Until(() => page.Cut.FindComponents<OnaPlotter.Components.Map.RoutePointsSheet>().Count == 1);
        await Assert.That(page.Cut.FindComponent<OnaPlotter.Components.Map.RoutePointsSheet>().Instance.Title).IsEqualTo("Route r1");
    }

    [Test]
    public async Task The_List_Of_A_Route_Takes_The_Place_Of_The_Menu_And_Goes_Once_The_Route_Is_Ended_From_It()
    {
        await using var page = await OpenAsync(followed: "r1");
        ShareRoutes(page);
        await page.Until(() => page.Calls.ContainsKey("SetActiveRoute"));
        await MenuAt(page, 47.1);

        await page.ClickAsync("Route points", ".map-context-menu");

        await Assert.That(page.Cut.FindAll(".map-context-menu")).IsEmpty();
        await Assert.That(page.Cut.FindAll(".route-points-card")).Count().IsEqualTo(1);
        await ChooseAsync(page, 1);
        await page.ClickAsync("End at WP 2", within: ".route-points-foot");
        await Assert.That(page.Cut.FindAll(".route-points-card")).IsEmpty();
        await Assert.That(page.Told).Contains("The route ends at WP 2 now");
    }

    // The popup still has it as a copy of this app.
    [Test]
    public async Task A_Copy_Somebody_Made_Their_Own_Is_Not_Deleted_As_One()
    {
        await using var page = await OpenAsync();

        await page.Cut.InvokeAsync(() => page.Cut.Instance.DeleteRouteById("r1", isTemporary: true));

        await Assert.That(page.Told).Contains(m => m.StartsWith("Delete route 'Route r1' failed"));
        await Assert.That(page.Kept("routes").Server.Keys).Contains("r1");
    }
}
