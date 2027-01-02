using System.Globalization;
using System.Net;
using System.Text.Json;
using Bunit;
using OnaPlotter.Models;
using OnaPlotter.Tests.Services.Routes;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>A link to the chart that also asks to navigate to what it shows, as
/// the Resources page's "Navigate" does. A link alone never sets a
/// course.</summary>
public class MapPageLinkNavigateTests
{
    private readonly CourseServer _course = new() { Boat = (46.9, 8) };
    private readonly List<string> _sent = [];

    private MapPageFixture Page()
    {
        var page = new MapPageFixture();
        page.Waypoints.Waypoints.Add(new() { Id = "w1", Name = "Buoy", Latitude = 47, Longitude = 8 });
        page.Notes.Notes.Add(new() { Id = "n1", Title = "Reef", Position = new() { Latitude = 47, Longitude = 8 } });
        var route = JsonSerializer.Deserialize<SignalkRoute>("""
            {"feature":{"type":"Feature","properties":{},
             "geometry":{"type":"LineString","coordinates":[[8.0,47.0],[8.1,47.1]]}}}
            """)!;
        (route.Id, route.Name) = ("r1", "Harbour run");
        page.Routes.Routes.Add(route);
        _course.Store("passage", 48, 49);
        _course.Store("r1", 47, 47.1);
        // A destination by href is answered here: the course server has no waypoints.
        _course.Before = name => name == "PUT destination" ? new(HttpStatusCode.OK) : null;
        page.Answer = r =>
        {
            if (!r.RequestUri!.AbsolutePath.Contains("/navigation/course")) return null;
            if (r.Method != HttpMethod.Get) _sent.Add(r.RequestUri.AbsolutePath.Split('/')[^1]);
            return _course.Http.SendAsync(new HttpRequestMessage(r.Method, r.RequestUri) { Content = r.Content });
        };
        return page;
    }

    private static Task OpenAsync(MapPageFixture page, string link, bool beforeResources = false) =>
        page.OpenAsync(link, beforeResources, MapDeepLink.NavigateState);

    [Test]
    [Arguments("focus=waypoint:w1", "destination", "PanTo", "Navigating to Buoy")]
    [Arguments("focus=note:n1", "destination", "OpenNotePopup", "Navigating to Reef")]
    [Arguments("focus=route:r1", "activeRoute", "FitBounds", "Navigating route 'Harbour run'")]
    public async Task It_Shows_The_Item_And_Sets_The_Course_Once(string link, string request, string shown, string told)
    {
        await using var page = Page();

        await OpenAsync(page, link);
        await page.ReadyAsync();

        await Assert.That(_sent).IsEquivalentTo([request]);
        await Assert.That(page.Calls.ContainsKey(shown)).IsTrue();
        await Assert.That(page.Toasts.Active.Select(t => t.Message)).Contains(told);
        await Assert.That(page.Address).EndsWith("/map");
        await Assert.That(page.HistoryState).IsNull();
    }

    [Test]
    [Arguments("focus=waypoint:w1")]
    [Arguments("focus=note:n1")]
    [Arguments("focus=route:r1")]
    public async Task A_Link_Alone_Sets_No_Course(string link)
    {
        await using var page = Page();

        await page.OpenAsync(link);
        await page.ReadyAsync();

        await Assert.That(_sent).IsEmpty();
        await Assert.That(page.Confirmations.CallCount).IsEqualTo(0);
    }

    [Test]
    [Arguments("focus=waypoint:gone", "Waypoint not found")]
    [Arguments("focus=note:gone", "Note not found")]
    [Arguments("focus=route:gone", "Route not found")]
    public async Task What_Is_Gone_Meanwhile_Sets_No_Course_And_Is_Told_Once(string link, string told)
    {
        await using var page = Page();

        await OpenAsync(page, link);
        await page.ReadyAsync();

        await Assert.That(_sent).IsEmpty();
        await Assert.That(page.Toasts.Active.Select(t => t.Message)).IsEquivalentTo([told]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Over_Another_Course_The_Helm_Is_Asked_First(bool replaces)
    {
        await using var page = Page();
        _course.Follow("passage", 0);
        var lists = new TaskCompletionSource();
        page.Waypoints.LoadHook = () => lists.Task;
        page.Confirmations.Holds = true;
        await OpenAsync(page, "focus=waypoint:w1", beforeResources: true);
        await page.ReceiveAsync("vessels.self",
            ("navigation.course.activeRoute",
                """{"href":"/resources/routes/passage","name":"Passage","pointIndex":0,"pointTotal":2,"reverse":false}"""),
            ("navigation.course.nextPoint.position", string.Create(CultureInfo.InvariantCulture,
                $$"""{"latitude":{{_course.Next!.Value.Lat}},"longitude":{{_course.Next!.Value.Lon}}}""")));
        await page.Cut.InvokeAsync(lists.SetResult);
        await page.Until(() => page.Confirmations.IsPending);

        await Assert.That(page.Confirmations.LastMessage).IsEqualTo("Replace active course 'Passage' with 'Buoy'?");
        // Already gone, so that a reload under the question asks for nothing.
        await Assert.That(page.Address).EndsWith("/map");
        await Assert.That(page.HistoryState).IsNull();
        await Assert.That(_sent).IsEmpty();

        await page.Cut.InvokeAsync(() => page.Confirmations.Resolve(replaces));
        await page.ReadyAsync();

        await Assert.That(_sent).IsEquivalentTo(replaces ? ["destination"] : Array.Empty<string>());
    }

    // The history keeps the entry of a page the helm left before its start was
    // through: going back to it must not set a course.
    [Test]
    public async Task The_Request_Is_Taken_From_The_History_As_The_Page_Opens()
    {
        await using var page = Page();
        var lists = new TaskCompletionSource();
        page.Waypoints.LoadHook = () => lists.Task;

        await OpenAsync(page, "focus=waypoint:w1", beforeResources: true);

        await Assert.That(page.HistoryState).IsNull();
        await page.LeaveAsync();
        page.GoTo("history");
        await page.Cut.InvokeAsync(lists.SetResult);
        await page.Until(() => page.Resources.IsLoaded);
        await page.Cut.InvokeAsync(() => { });
        await Assert.That(_sent).IsEmpty();
    }
}
