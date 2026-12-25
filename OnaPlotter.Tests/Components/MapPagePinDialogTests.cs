using System.Text.Json;
using System.Text.Json.Nodes;
using Bunit;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Components;

/// <summary>The dialogs for a waypoint, a note and a round region, from the
/// chart's context menu or the Layers panel to the server.</summary>
public class MapPagePinDialogTests
{
    private const string Dialog = ".waypoint-dialog";

    [Test]
    public async Task A_Waypoint_Is_Saved_As_Entered_Where_The_Chart_Was_Pressed()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        NewWaypoint? saved = null;
        page.Waypoints.CreateHook = wp =>
        {
            saved = wp;
            return ResourceWriteResult<SignalkWaypoint>.Stored(new() { Id = wp.Id, Name = wp.Name, Latitude = wp.Latitude, Longitude = wp.Longitude });
        };
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Create Waypoint");

        await page.Cut.Find("[aria-label='Waypoint name']").InputAsync(new() { Value = "Hanko" });
        await page.Cut.Find("[aria-label='Waypoint description']").InputAsync(new() { Value = "Fuel berth" });
        await page.ClickAsync("Save", Dialog);

        await Assert.That(saved).IsEqualTo(new NewWaypoint(saved!.Id, "Hanko", 47, 8, "Fuel berth"));
        await Assert.That(page.Cut.FindAll(Dialog)).IsEmpty();
    }

    [Test]
    public async Task A_Refused_Save_Keeps_The_Dialog_And_Cancel_Closes_It()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        page.Waypoints.CreateHook = _ => ResourceWriteResult<SignalkWaypoint>.Refused("read only");
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Create Waypoint");
        await page.Cut.Find("[aria-label='Waypoint name']").InputAsync(new() { Value = "Hanko" });

        await page.ClickAsync("Save", Dialog);
        await Assert.That(page.Cut.Find("[aria-label='Waypoint name']").GetAttribute("value")).IsEqualTo("Hanko");
        await Assert.That(page.Toasts.Active.Single().Level).IsEqualTo(ToastLevel.Error);

        await page.ClickAsync("Cancel", Dialog);
        await Assert.That(page.Cut.FindAll(Dialog)).IsEmpty();
    }

    [Test]
    public async Task A_Note_Asks_For_A_Title()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.OpenContextMenuAsync();

        await page.ClickAsync("Add Note");

        await Assert.That(page.Cut.Find($"{Dialog} .hud-label").TextContent).IsEqualTo("Add Note");
        await Assert.That(page.Cut.FindAll("[aria-label='Note title'], [aria-label='Note description']")).Count().IsEqualTo(2);
    }

    private static Task EnterAsync(MapPageFixture page, string label, string value) =>
        page.Cut.InvokeAsync(() => page.Cut.Find($"[aria-label='{label}']").InputAsync(new() { Value = value }));

    private static string? Entered(MapPageFixture page, string label) =>
        page.Cut.Find($"[aria-label='{label}']").GetAttribute("value");

    [Test]
    [Arguments("Create Waypoint", "Waypoint name", "waypoints")]
    [Arguments("Add Note", "Note title", "notes")]
    [Arguments("Add Region", "Region title", "regions")]
    public async Task A_Lost_Answer_Keeps_The_Dialog_And_Its_Place_And_The_Next_Save_Writes_Over_It(
        string item, string label, string type)
    {
        await using var page = await new MapPageFixture(keepsResources: true).RenderAsync();
        var server = page.Kept(type);
        await page.OpenContextMenuAsync();
        await page.ClickAsync(item);
        await EnterAsync(page, label, "Wreck");
        server.BeforeAnswer = () => throw new HttpRequestException("connection lost");
        await page.ClickAsync("Save", Dialog);
        await Assert.That(page.Told).Contains(m => m.Contains("may have been saved"));
        await Assert.That(Entered(page, label)).IsEqualTo("Wreck");

        // The dialog does not block the chart's menu.
        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnMapContextMenu(48, 9, 100, 100, 768, 10));
        server.BeforeAnswer = null;
        await page.ClickAsync("Save", Dialog);

        await Assert.That(page.Cut.FindAll(Dialog)).IsEmpty();
        var (first, second) = (server.Sent[0], server.Sent[1]);
        await Assert.That(second.Id).IsEqualTo(first.Id);
        // A signalk-server takes no other id for a new resource.
        await Assert.That(Guid.Parse(first.Id).Version).IsEqualTo(4);
        await Assert.That(second.Body.ToJsonString()).IsEqualTo(first.Body.ToJsonString());
    }

    [Test]
    public async Task The_Answer_To_The_Save_Of_A_Circle_Does_Not_Close_The_Dialog_Of_The_Next_One()
    {
        await using var page = await new MapPageFixture(keepsResources: true).RenderAsync();
        var regions = page.Kept("regions");
        var answer = new TaskCompletionSource();
        regions.Gate = answer.Task;
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add Region");
        await EnterAsync(page, "Region title", "Rock");
        var save = page.ClickAsync("Save", Dialog);
        await page.Until(() => regions.Writes == 1);
        await page.ClickAsync("Cancel", Dialog);
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add Region");
        await EnterAsync(page, "Region title", "Wreck");

        answer.SetResult();
        await save;

        await Assert.That(page.Told).Contains("Saved region 'Rock'");
        await Assert.That(Entered(page, "Region title")).IsEqualTo("Wreck");
        await page.ClickAsync("Save", Dialog);
        await Assert.That(page.Cut.FindAll(Dialog)).IsEmpty();
        await Assert.That(regions.Server.Values.Select(r => r["name"]!.GetValue<string>())).IsEquivalentTo(["Rock", "Wreck"]);
    }

    [Test]
    [Arguments("waypoints", "Waypoints", "name", "Edit name + description", "Waypoint description",
        """{"name":"Dock","description":"Shallow","feature":{"type":"Feature","properties":{},"geometry":{"type":"Point","coordinates":[8,47]}}}""")]
    [Arguments("notes", "Notes", "title", "Edit title + description", "Note description",
        """{"title":"Dock","description":"Shallow","position":{"latitude":47,"longitude":8}}""")]
    public async Task An_Edit_Writes_Only_What_Was_Changed(
        string type, string section, string nameField, string edit, string label, string stored)
    {
        await using var page = new MapPageFixture(keepsResources: true);
        var server = page.Kept(type);
        server.Server["x1"] = JsonNode.Parse(stored)!;
        await page.RenderAsync();
        await page.ClickInLayersAsync(section, "Dock", edit);
        // Another client renames it meanwhile.
        server.Server["x1"]![nameField] = "Quay";

        await EnterAsync(page, label, "Deep");
        await page.ClickAsync("Save", Dialog);

        var (id, sent) = server.Sent.Single();
        await Assert.That((id, sent[nameField]!.GetValue<string>(), sent["description"]!.GetValue<string>()))
            .IsEqualTo(("x1", "Quay", "Deep"));
    }

    [Test]
    public async Task Of_A_Note_That_Is_Gone_The_Next_Save_Makes_A_New_One_In_Its_Place()
    {
        await using var page = new MapPageFixture(keepsResources: true);
        var notes = page.Kept("notes");
        notes.Server["n1"] = JsonNode.Parse(
            """{"title":"Dock","description":"Shallow","position":{"latitude":47.5,"longitude":8.5},"mimeType":"text/plain"}""")!;
        await page.RenderAsync();
        await page.ClickInLayersAsync("Notes", "Dock", "Edit title + description");
        notes.Server.Remove("n1");
        await EnterAsync(page, "Note title", "Pier");

        await page.ClickAsync("Save", Dialog);
        await Assert.That(page.Told).Contains(m => m.EndsWith("Save again to store it as a new note"));
        await Assert.That(notes.Writes).IsEqualTo(0);
        await page.ClickAsync("Save", Dialog);

        await Assert.That(page.Cut.FindAll(Dialog)).IsEmpty();
        var (id, note) = notes.Sent.Single();
        await Assert.That(id).IsNotEqualTo("n1");
        await Assert.That((note["title"]!.GetValue<string>(), note["description"]!.GetValue<string>())).IsEqualTo(("Pier", "Shallow"));
        await Assert.That(note["position"]!.ToJsonString()).IsEqualTo("""{"latitude":47.5,"longitude":8.5}""");
    }

    [Test]
    public async Task A_Waypoint_That_Becomes_A_Mob_One_Is_Neither_Edited_Nor_Deleted_In_The_Middle_Of_Either_Nor_Afterwards()
    {
        static JsonNode Buoy(string properties) => JsonNode.Parse(
            $$"""{"name":"Buoy","feature":{"type":"Feature","properties":{{properties}},"geometry":{"type":"Point","coordinates":[8,47]} } }""")!;
        await using var page = new MapPageFixture(keepsResources: true);
        var waypoints = page.Kept("waypoints");
        waypoints.Server["w1"] = Buoy("{}");
        await page.RenderAsync();
        await page.ClickInLayersAsync("Waypoints", "Buoy", "Edit name + description");
        await EnterAsync(page, "Waypoint name", "Mark");
        waypoints.Server["w1"] = Buoy("""{"isMob":true}""");
        await page.ClickAsync("Save", Dialog);
        await Assert.That(page.Told).Contains(m => m.Contains("it is a MOB waypoint"));
        await page.ClickAsync("Cancel", Dialog);

        void Receive(JsonNode waypoint) =>
            page.Resources.HandleResourceDelta("waypoints", "w1", JsonSerializer.SerializeToElement(waypoint));
        await page.Cut.InvokeAsync(() => Receive(Buoy("{}")));
        page.Confirmations.WhileAsked = () => Receive(Buoy("""{"isMob":true}"""));
        await page.ClickInLayersAsync("Waypoints", "Buoy", "Delete waypoint");

        await Assert.That(page.Confirmations.CallCount).IsEqualTo(1);
        await Assert.That(page.Told).Contains(m => m.StartsWith("MOB waypoint 'Buoy' cannot be deleted"));
        await Assert.That(waypoints.Writes).IsEqualTo(0);
        // Its row stays, without the buttons for either.
        await page.Until(() => page.Cut.FindAll("button[title='Edit name + description'], button[title='Delete waypoint']").Count == 0);
        await Assert.That(page.Cut.FindAll("button[title='Center the map on this waypoint']")).Count().IsEqualTo(1);
    }
}
