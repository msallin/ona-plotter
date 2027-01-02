using System.Globalization;
using System.Net;
using System.Text.Json;
using Bunit;
using OnaPlotter.Models;
using OnaPlotter.Tests.Services.Routes;

namespace OnaPlotter.Tests.Components;

/// <summary>What the chart's go-to buttons ask the helm before they replace a
/// course, and tell once the server took the new one or refused it.</summary>
public class MapPageNavigateTests
{
    private static async Task<MapPageFixture> PageAsync(HttpStatusCode course)
    {
        var page = new MapPageFixture
        {
            Answer = r => r.Method == HttpMethod.Put && r.RequestUri!.AbsolutePath.Contains("/navigation/course/")
                ? Task.FromResult(new HttpResponseMessage(course))
                : null,
        };
        page.Waypoints.Waypoints.Add(new() { Id = "w1", Name = "Buoy", Latitude = 47, Longitude = 8 });
        page.Notes.Notes.Add(new() { Id = "n1", Title = "Reef", Position = new() { Latitude = 47, Longitude = 8 } });
        page.Routes.Routes.Add(new() { Id = "r1", Name = "Harbour run" });
        return await page.RenderAsync();
    }

    private static async Task GoAsync(MapPageFixture page, string to)
    {
        if (to == "here")
        {
            await page.OpenContextMenuAsync();
            await page.ClickAsync("Navigate here");
            return;
        }
        await page.Cut.InvokeAsync(() => to switch
        {
            "waypoint" => page.Cut.Instance.NavigateToWaypointById("w1"),
            "note" => page.Cut.Instance.NavigateToNoteById("n1"),
            _ => page.Cut.Instance.NavigateRouteById("r1"),
        });
    }

    [Test]
    [Arguments("here", "Navigating to 47°00.000'N 008°00.000'E", "Navigate failed")]
    [Arguments("waypoint", "Navigating to Buoy", "Navigate failed")]
    [Arguments("note", "Navigating to Reef", "Navigate failed")]
    [Arguments("route", "Navigating route 'Harbour run'", "Navigate failed")]
    public async Task A_Course_Is_Told_As_Set_Or_As_Refused(string to, string set, string refused)
    {
        await using (var page = await PageAsync(HttpStatusCode.OK))
        {
            await GoAsync(page, to);
            await Assert.That(page.Toasts.Active.Select(t => (t.Message, t.Level)))
                .IsEquivalentTo([(set, ToastLevel.Success)]);
        }

        await using (var page = await PageAsync(HttpStatusCode.Forbidden))
        {
            await GoAsync(page, to);
            var told = await Assert.That(page.Toasts.Active).HasSingleItem();
            await Assert.That(told!.Level).IsEqualTo(ToastLevel.Error);
            await Assert.That(told.Message).StartsWith(refused);
        }
    }

    // The Layers panel lists what the server keeps, also what has no place.
    [Test]
    [Arguments("Waypoints", "Lost buoy", "Centre the chart on this waypoint")]
    [Arguments("Waypoints", "Half a place", "Centre the chart on this waypoint")]
    [Arguments("Waypoints", "Lost buoy", "Navigate to this waypoint")]
    [Arguments("Notes", "Lost reef", "Centre the chart on this note")]
    [Arguments("Notes", "Lost reef", @"Navigate to this note\'s position")]
    public async Task What_Has_No_Position_Cannot_Be_Gone_To_And_The_Helm_Is_Told(string section, string name, string button)
    {
        List<string> sent = [];
        await using var page = new MapPageFixture
        {
            Answer = r =>
            {
                if (r.Method != HttpMethod.Get) sent.Add(r.RequestUri!.AbsolutePath);
                return null;
            },
        };
        page.Waypoints.Waypoints.AddRange([new() { Id = "w1", Name = "Lost buoy" }, new() { Id = "w2", Name = "Half a place", Latitude = 47 }]);
        page.Notes.Notes.Add(new() { Id = "n1", Title = "Lost reef" });
        await page.RenderAsync();

        await page.ClickInLayersAsync(section, name, button);

        await Assert.That(page.Toasts.Active.Select(t => (t.Message, t.Level)))
            .IsEquivalentTo([($"'{name}' has no position", ToastLevel.Warning)]);
        await Assert.That(sent).IsEmpty();
        await Assert.That(page.Calls).DoesNotContainKey("PanTo");
    }

    // --- Over a course that is there already ------------------------------------

    private readonly CourseServer _course = new() { Boat = (46.9, 8) };

    /// <summary>The page with a waypoint and a note at 47 N 8 E, and the course
    /// as the server has it: a route "Passage", a point, or none.</summary>
    private async Task<MapPageFixture> UnderWayAsync(string? route = null, double? to = null, bool toWaypoint = false)
    {
        var page = new MapPageFixture();
        page.Waypoints.Waypoints.Add(new() { Id = "w1", Name = "Buoy", Latitude = 47, Longitude = 8 });
        page.Notes.Notes.Add(new() { Id = "n1", Title = "Reef", Position = new() { Latitude = 47, Longitude = 8 } });
        _course.Store("passage", 48, 49);
        _course.Store("third", 50, 51);
        if (route is not null) _course.Follow(route, 0);
        else if (to is { } lat) _course.Go((lat, 8));
        // A destination by href is answered here: the course server has no waypoints.
        if (toWaypoint) _course.Before = name => name == "PUT destination" ? new(HttpStatusCode.OK) : null;
        page.Answer = r => r.RequestUri!.AbsolutePath.Contains("/navigation/course")
            ? _course.Http.SendAsync(new HttpRequestMessage(r.Method, r.RequestUri) { Content = r.Content })
            : null;
        await page.RenderAsync();
        string point = _course.Next is not { } next ? "null"
            : string.Create(CultureInfo.InvariantCulture, $$"""{"latitude":{{next.Lat}},"longitude":{{next.Lon}}}""");
        await page.ReceiveAsync("vessels.self",
            ("navigation.course.activeRoute", _course.ActiveId is null ? "null"
                : """{"href":"/resources/routes/passage","name":"Passage","pointIndex":0,"pointTotal":2,"reverse":false}"""),
            ("navigation.course.nextPoint.position", point));
        return page;
    }

    [Test]
    [Arguments("waypoint", "passage", "Replace active course 'Passage' with 'Buoy'?")]
    [Arguments("note", "passage", "Replace active course 'Passage' with 'Reef'?")]
    [Arguments("here", null, "Replace the active course with '")]
    [Arguments("waypoint", null, "Replace the active course with 'Buoy'?")]
    public async Task Over_Another_Course_The_Helm_Is_Asked_And_A_No_Keeps_It(string to, string? route, string question)
    {
        await using var page = await UnderWayAsync(route, to: 45);
        page.Confirmations.AutoConfirm = false;

        await GoAsync(page, to);

        await Assert.That(page.Confirmations.LastMessage).StartsWith(question);
        await Assert.That((page.Confirmations.CallCount, page.Confirmations.ConfirmLabel)).IsEqualTo((1, "Replace"));
        await Assert.That(_course.Changes).IsEmpty();
    }

    [Test]
    [Arguments("note", null)]
    [Arguments("note", 47.0)]
    [Arguments("waypoint", 47.0)]
    public async Task Without_A_Course_Or_To_Where_It_Goes_Already_Nothing_Is_Asked(string to, double? courseTo)
    {
        await using var page = await UnderWayAsync(to: courseTo, toWaypoint: to == "waypoint");

        await GoAsync(page, to);

        await Assert.That(page.Confirmations.CallCount).IsEqualTo(0);
        await Assert.That(page.Told.Single()).StartsWith("Navigating to ");
    }

    // The helm agreed to replace the course named, not the one set since.
    [Test]
    [Arguments("passage")]
    [Arguments(null)]
    public async Task A_Course_Set_While_The_Helm_Was_Asked_Is_Not_Replaced(string? route)
    {
        await using var page = await UnderWayAsync(route, to: 45);
        page.Confirmations.WhileAsked = () => _course.Follow("third", 0);

        await GoAsync(page, "note");

        await Assert.That(page.Told).Contains("Navigate failed: the course has changed, check the next waypoint");
        await Assert.That(_course.ActiveId).IsEqualTo("third");
    }

    [Test]
    public async Task A_Course_That_Ended_While_The_Helm_Was_Asked_Holds_Nothing_Back()
    {
        await using var page = await UnderWayAsync("passage");
        page.Confirmations.WhileAsked = () => _course.Go(null);

        await GoAsync(page, "note");

        await Assert.That(page.Told).Contains("Navigating to Reef");
        await Assert.That(_course.Next).IsEqualTo((47.0, 8.0));
    }

    private static void Keep(MapPageFixture page, string to, string json) => page.Resources.HandleResourceDelta(
        to == "waypoint" ? "waypoints" : "notes", to == "waypoint" ? "w1" : "n1", JsonDocument.Parse(json).RootElement);

    private static string At(string to, double latitude) => to == "waypoint"
        ? string.Create(CultureInfo.InvariantCulture,
            $$$"""{"name":"Buoy","feature":{"type":"Feature","geometry":{"type":"Point","coordinates":[8,{{{latitude}}}]},"properties":{} } }""")
        : string.Create(CultureInfo.InvariantCulture,
            $$$"""{"title":"Reef","position":{"latitude":{{{latitude}}},"longitude":8}}""");

    // The question can stay open while another plotter changes what it names.
    [Test]
    [Arguments("waypoint", "Waypoint not found")]
    [Arguments("note", "Note not found")]
    public async Task What_Is_Gone_Once_The_Helm_Has_Answered_Is_Not_Gone_To(string to, string told) =>
        await NothingIsSentAsync(to, page => Keep(page, to, "null"), told);

    // The store keeps a waypoint's last place and drops a note that lost its
    // position: this is what the types allow, not what a server's change does.
    [Test]
    [Arguments("waypoint", "'Buoy' has no position")]
    [Arguments("note", "'Reef' has no position")]
    public async Task What_Has_No_Position_Once_The_Helm_Has_Answered_Is_Not_Gone_To(string to, string told) =>
        await NothingIsSentAsync(to, page =>
        {
            if (to == "waypoint") page.Resources.GetWaypoint("w1")!.Latitude = null;
            else page.Resources.GetNote("n1")!.Position = null;
        }, told);

    private async Task NothingIsSentAsync(string to, Action<MapPageFixture> whileAsked, string told)
    {
        await using var page = await UnderWayAsync(to: 45, toWaypoint: true);
        page.Confirmations.WhileAsked = () => whileAsked(page);

        await GoAsync(page, to);

        await Assert.That(page.Told).IsEquivalentTo([told]);
        await Assert.That(_course.Changes).IsEmpty();
        await Assert.That(_course.Next).IsEqualTo((45.0, 8.0));
    }

    [Test]
    public async Task A_Note_Moved_While_The_Helm_Was_Asked_Is_Gone_To_Where_It_Is()
    {
        await using var page = await UnderWayAsync(to: 45);
        page.Confirmations.WhileAsked = () => Keep(page, "note", At("note", 47.5));

        await GoAsync(page, "note");

        await Assert.That(_course.Next).IsEqualTo((47.5, 8.0));
    }

    // The server reads the waypoint by its href: the course is to where it is
    // now, and the plotter's own, though the stream has not told it.
    [Test]
    public async Task A_Waypoint_Moved_While_The_Helm_Was_Asked_Holds_The_Next_Go_To_Not_Back()
    {
        await using var page = await UnderWayAsync(to: 45);
        page.Confirmations.WhileAsked = () =>
        {
            page.Confirmations.WhileAsked = null;
            Keep(page, "waypoint", At("waypoint", 47.5));
        };
        _course.Before = name =>
        {
            if (name != "PUT destination") return null;
            _course.Before = null;
            _course.Go((47.5, 8));
            return new(HttpStatusCode.OK);
        };
        await GoAsync(page, "waypoint");

        await GoAsync(page, "note");

        await Assert.That(page.Told).IsEquivalentTo(["Navigating to Buoy", "Navigating to Reef"]);
        await Assert.That(_course.Next).IsEqualTo((47.0, 8.0));
    }

    [Test]
    public async Task Without_The_Servers_Course_Nothing_Is_Sent_And_The_Course_Stays()
    {
        await using var page = await UnderWayAsync(to: 45);
        _course.Before = name => name == "GET course" ? new(HttpStatusCode.InternalServerError) : null;

        await GoAsync(page, "note");

        await Assert.That(page.Told.Single()).StartsWith("Navigate failed: ");
        await Assert.That(_course.Changes).IsEmpty();
        await Assert.That(_course.Next).IsEqualTo((45.0, 8.0));
    }
}
