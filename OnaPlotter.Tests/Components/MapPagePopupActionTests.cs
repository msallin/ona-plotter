using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bunit;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests.Components;

/// <summary>What the popups of the waypoints, notes, regions and routes ask the
/// Map page for: the edits, and what cannot be had, because the thing is gone,
/// the server refuses, or it has no place. What else goes through is in
/// MapPageResourcesTests and MapPageNavigateTests.</summary>
public class MapPagePopupActionTests
{
    private static readonly string[] s_types = ["routes", "waypoints", "notes", "regions"];

    /// <summary>The page with one of each kind, "x1", on a server that
    /// keeps them.</summary>
    private static async Task<MapPageFixture> PageAsync()
    {
        var page = new MapPageFixture(keepsResources: true);
        page.Settings.EnabledRouteIds = new HashSet<string> { "x1" };
        page.Kept("routes").Server["x1"] = JsonNode.Parse(
            """{"name":"Coast","feature":{"type":"Feature","properties":{},"geometry":{"type":"LineString","coordinates":[[8,47],[8.1,47]]}}}""")!;
        page.Kept("waypoints").Server["x1"] = JsonNode.Parse(
            """{"name":"Buoy","feature":{"type":"Feature","properties":{},"geometry":{"type":"Point","coordinates":[8,47]}}}""")!;
        page.Kept("notes").Server["x1"] = JsonNode.Parse("""{"title":"Shop","position":{"latitude":47,"longitude":8}}""")!;
        page.Kept("regions").Server["x1"] = JsonNode.Parse(
            """{"name":"Reef","feature":{"type":"Feature","properties":{},"geometry":{"type":"Polygon","coordinates":[[[8,47],[8.1,47],[8.1,47.1],[8,47]]]}}}""")!;
        return await page.RenderAsync();
    }

    private static Task AskAsync(MapPageFixture page, string action) => page.Cut.InvokeAsync(() =>
    {
        var popup = page.Cut.Instance;
        return action switch
        {
            "delete waypoint" => popup.DeleteWaypoint("x1"),
            "go to waypoint" => popup.NavigateToWaypointById("x1"),
            "edit waypoint" => popup.WaypointEdit("x1"),
            "share waypoint" => popup.WaypointShare("x1"),
            "delete note" => popup.DeleteNote("x1"),
            "go to note" => popup.NavigateToNoteById("x1"),
            "edit note" => popup.NoteEdit("x1"),
            "share note" => popup.NoteShare("x1"),
            "delete region" => popup.DeleteRegion("x1"),
            "edit region" => popup.EditRegion("x1"),
            "edit route" => popup.EditRouteById("x1"),
            _ => popup.DeleteRouteById("x1", isTemporary: false),
        };
    });

    /// <summary>The popup is up until the page has taken the deletion
    /// over.</summary>
    [Test]
    [Arguments("delete waypoint", "Waypoint not found")]
    [Arguments("go to waypoint", "Waypoint not found")]
    [Arguments("edit waypoint", "Waypoint not found")]
    [Arguments("share waypoint", "Waypoint not found")]
    [Arguments("delete note", "Note not found")]
    [Arguments("go to note", "Note not found")]
    [Arguments("edit note", "Note not found")]
    [Arguments("share note", "Note not found")]
    [Arguments("delete region", "Region not found")]
    [Arguments("edit region", "Region not found")]
    [Arguments("edit route", "Route not found")]
    [Arguments("delete route", "Route not found")]
    public async Task What_Another_Client_Has_Just_Deleted_Is_Not_Found_And_Nothing_Is_Done(string action, string told)
    {
        await using var page = await PageAsync();
        int sent = 0;
        page.Answer = request =>
        {
            sent++;
            return null;
        };

        await page.Cut.InvokeAsync(() =>
        {
            foreach (string type in s_types)
                page.Resources.HandleResourceDelta(type, "x1", JsonDocument.Parse("null").RootElement);
            return AskAsync(page, action);
        });

        await Assert.That(page.Toasts.Active.Select(t => (t.Message, t.Level))).IsEquivalentTo([(told, ToastLevel.Warning)]);
        await Assert.That(sent).IsEqualTo(0);
        await Assert.That(page.Cut.FindAll(".waypoint-dialog, .route-edit-bar")).IsEmpty();
    }

    // Popups, Layers and links all come through here, so each asks once.
    [Test]
    [Arguments("delete waypoint", "waypoints", "Delete waypoint 'Buoy'?")]
    [Arguments("delete note", "notes", "Delete note 'Shop'?")]
    [Arguments("delete region", "regions", "Delete region 'Reef'?")]
    [Arguments("delete route", "routes", "Delete route 'Coast'?")]
    public async Task A_Delete_Is_Asked_By_Name_And_A_Cancel_Keeps_It(string action, string type, string question)
    {
        await using var page = await PageAsync();
        page.Confirmations.AutoConfirm = false;

        await AskAsync(page, action);

        await Assert.That((page.Confirmations.CallCount, page.Confirmations.LastMessage, page.Confirmations.ConfirmLabel))
            .IsEqualTo((1, question, "Delete"));
        await Assert.That(page.Kept(type).Writes).IsEqualTo(0);
    }

    [Test]
    [Arguments("delete waypoint", "waypoints", "Waypoint not found")]
    [Arguments("delete note", "notes", "Note not found")]
    [Arguments("delete region", "regions", "Region not found")]
    [Arguments("delete route", "routes", "Route not found")]
    public async Task What_Is_Deleted_While_The_Helm_Is_Asked_Is_Not_Found(string action, string type, string told)
    {
        await using var page = await PageAsync();
        page.Confirmations.WhileAsked = () =>
            page.Resources.HandleResourceDelta(type, "x1", JsonDocument.Parse("null").RootElement);

        await AskAsync(page, action);

        await Assert.That(page.Toasts.Active.Select(t => (t.Message, t.Level))).IsEquivalentTo([(told, ToastLevel.Warning)]);
        await Assert.That(page.Kept(type).Writes).IsEqualTo(0);
    }

    [Test]
    public async Task A_Waypoint_That_Is_A_Mob_One_By_The_Answer_Is_Kept()
    {
        await using var page = await PageAsync();
        page.Confirmations.WhileAsked = () => page.Resources.HandleResourceDelta("waypoints", "x1", JsonElement.Parse(
            """{"name":"Buoy","feature":{"type":"Feature","properties":{"isMob":true},"geometry":{"type":"Point","coordinates":[8,47]}}}"""));

        await AskAsync(page, "delete waypoint");

        await Assert.That(page.Told).Contains("MOB waypoint 'Buoy' cannot be deleted (persistent history)");
        await Assert.That(page.Kept("waypoints").Writes).IsEqualTo(0);
    }

    [Test]
    [Arguments("delete waypoint", "waypoints", "Delete waypoint 'Buoy' failed")]
    [Arguments("delete note", "notes", "Delete note 'Shop' failed")]
    [Arguments("delete region", "regions", "Delete region 'Reef' failed")]
    [Arguments("delete route", "routes", "Delete route 'Coast' failed")]
    public async Task What_The_Server_Does_Not_Delete_Stays_On_The_Chart(string action, string type, string told)
    {
        await using var page = await PageAsync();
        page.Kept(type).Refuse = HttpStatusCode.Forbidden;
        int drawn = page.Log.Count;

        await AskAsync(page, action);

        await Assert.That(page.Told.Single()).StartsWith(told);
        await Assert.That(page.Kept(type).Writes).IsEqualTo(1);
        await Assert.That(page.Log.Skip(drawn).Select(c => c.Function)).DoesNotContain(f => f.StartsWith("Remove"));
        await Assert.That(page.Settings.EnabledRouteIds).IsEquivalentTo(["x1"]);
    }

    [Test]
    [Arguments("edit waypoint", ".waypoint-dialog")]
    [Arguments("edit note", ".waypoint-dialog")]
    [Arguments("edit region", ".route-edit-bar")]
    public async Task The_Edit_Is_Open_As_Soon_As_The_Popup_Asks_For_It(string action, string opened)
    {
        await using var page = await PageAsync();

        await AskAsync(page, action);

        await Assert.That(page.Cut.FindAll(opened).Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("note", null)]
    [Arguments("waypoint", null)]
    [Arguments("waypoint", 47.0)]
    public async Task What_Has_No_Position_Is_Not_Shared_And_The_Helm_Is_Told(string what, double? latitude)
    {
        await using var page = new MapPageFixture();
        page.Waypoints.Waypoints.Add(new() { Id = "x1", Name = "Lost", Latitude = latitude });
        page.Notes.Notes.Add(new() { Id = "x1", Title = "Lost" });
        var files = page.JSInterop.SetupModule("./js/platform/fileTransfer.js");
        await page.RenderAsync();

        await AskAsync(page, "share " + what);

        await Assert.That(page.Told).IsEquivalentTo(["'Lost' has no position"]);
        await Assert.That(files.Invocations["shareOrCopy"]).IsEmpty();
    }
}
