using System.Net;
using Bunit;
using OnaPlotter.Models;

namespace OnaPlotter.Tests.Components;

/// <summary>What the chart's go-to buttons tell the helm once the server took
/// the course or refused it.</summary>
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
            await page.ClickAsync("Navigate Here");
            return;
        }
        await page.Cut.InvokeAsync(() => to switch
        {
            "waypoint" => page.Cut.Instance.WaypointGoTo("w1"),
            "note" => page.Cut.Instance.NoteGoTo("n1"),
            _ => page.Cut.Instance.ActivateRouteById("r1"),
        });
    }

    [Test]
    [Arguments("here", "Navigating to 47°00.000'N 008°00.000'E", "Navigate failed")]
    [Arguments("waypoint", "Navigating to Buoy", "Navigate failed")]
    [Arguments("note", "Navigating to Reef", "Navigate failed")]
    [Arguments("route", "Navigating route 'Harbour run'", "Start route failed")]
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
    [Arguments("Waypoints", "Lost buoy", "Center the map on this waypoint")]
    [Arguments("Waypoints", "Half a place", "Center the map on this waypoint")]
    [Arguments("Waypoints", "Lost buoy", "Navigate to this waypoint")]
    [Arguments("Notes", "Lost reef", "Center the map on this note")]
    [Arguments("Notes", "Lost reef", @"Set this note\'s position as the navigation destination")]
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
}
