using System.Text.Json;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Tests.Services.Resources;
using OnaPlotter.Utilities;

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

    // The phone's alarm banner makes room for a dialog as for a bottom panel.
    [Test]
    [Arguments("Create Waypoint")]
    [Arguments("Add Note")]
    [Arguments("Add Region")]
    public async Task An_Open_Dialog_Counts_As_A_Bottom_Panel(string item)
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.OpenContextMenuAsync();

        await page.ClickAsync(item);
        await Assert.That(page.Chrome.BottomPanelOpen).IsTrue();

        await page.ClickAsync("Cancel", Dialog);
        await Assert.That(page.Chrome.BottomPanelOpen).IsFalse();
    }

    // Picks an entry of the bar's Add menu.
    private static async Task AddAsync(MapPageFixture page, string what)
    {
        await page.ClickAsync("Add waypoint / note / region / route at map centre");
        await page.Cut.InvokeAsync(() => page.Cut.FindAll(".ctrl-btn-overflow .ctrl-more-item")
            .Single(b => b.TextContent.Contains(what)).ClickAsync(new()));
    }

    [Test]
    public async Task The_Add_Button_Creates_At_The_Charts_Center_And_Not_Where_The_Chart_Was_Pressed()
    {
        await using var page = await new MapPageFixture(keepsResources: true).RenderAsync();
        await page.OpenContextMenuAsync();
        var (lat, lon) = await page.Cut.InvokeAsync(() => page.Layers.View.GetMapCenter()!.Value);
        await Assert.That((lat, lon)).IsNotEqualTo((47.0, 8.0));

        await AddAsync(page, "Waypoint");
        await page.ClickAsync("Save", Dialog);
        await AddAsync(page, "Note");
        await page.ClickAsync("Save", Dialog);
        await AddAsync(page, "Region");

        var at = page.Kept("waypoints").Server.Values.Single()["feature"]!["geometry"]!["coordinates"]!;
        await Assert.That((at[1]!.GetValue<double>(), at[0]!.GetValue<double>())).IsEqualTo((lat, lon));
        var note = page.Kept("notes").Server.Values.Single()["position"]!;
        await Assert.That((note["latitude"]!.GetValue<double>(), note["longitude"]!.GetValue<double>())).IsEqualTo((lat, lon));
        await Assert.That(page.LastCall("SetCirclePreview")!.Take(2)).IsEquivalentTo(new object?[] { lat, lon });
    }

    [Test]
    [Arguments("Create Waypoint")]
    [Arguments("Add Note")]
    public async Task The_Dialogs_Buttons_Are_Cancel_And_Then_Save(string menu)
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.OpenContextMenuAsync();

        await page.ClickAsync(menu);

        await Assert.That(await page.Cut.InvokeAsync(() => string.Join("|",
            page.Cut.FindAll(".dialog-actions button").Select(b => b.TextContent.Trim())))).IsEqualTo("Cancel|Save");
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
    public async Task A_Region_Dialog_Opens_Empty_At_250_M_With_The_Shape_Picked_Last()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add Region");
        await EnterAsync(page, "Region title", "Rock");
        await EnterAsync(page, "Region description", "Steep");
        await page.ClickAsync("500 m", Dialog);
        await page.Cut.InvokeAsync(() => page.Cut.Find($"{Dialog} input[type=checkbox]").ChangeAsync(new() { Value = true }));

        await page.Cut.ChooseAsync("Polygon", Dialog);

        await Assert.That(Entered(page, "Region title")).IsEqualTo("Rock");
        await Assert.That(page.Cut.Find($"{Dialog} input[type=checkbox]").HasAttribute("checked")).IsTrue();
        await Assert.That(page.Log.Last(c => c.Function.EndsWith("CirclePreview")).Function).IsEqualTo("ClearCirclePreview");
        await page.ClickAsync("Cancel", Dialog);
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add Region");

        await Assert.That(page.Cut.Segments(Dialog).Single(s => s.Chosen).Label).IsEqualTo("Polygon");
        await page.Cut.ChooseAsync("Circle", Dialog);
        await Assert.That((Entered(page, "Region title"), Entered(page, "Region description"))).IsEqualTo(("", ""));
        await Assert.That(page.Cut.Find($"{Dialog} input[type=checkbox]").HasAttribute("checked")).IsFalse();
        await Assert.That(page.Cut.FindAll($"{Dialog} .region-radius-chips button").Select(b => b.TextContent))
            .IsEquivalentTo(["100 m", "250 m", "500 m", "1 nm", "2 nm"]);
        await Assert.That(page.Cut.Find($"{Dialog} .region-radius-chips .active").TextContent).IsEqualTo("250 m");
        await Assert.That(page.LastCall("SetCirclePreview")![^1]).IsEqualTo(250.0);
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
    [Arguments("waypoints", "Waypoints", "name", "Edit name, position and description", "Waypoint description",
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

    private const string StoredDock =
        """{"name":"Dock","description":"Shallow","feature":{"type":"Feature","properties":{},"geometry":{"type":"Point","coordinates":[8.123456789,47.987654321]}}}""";

    private static async Task<(MapPageFixture Page, FakeResourceServer Server)> EditDockAsync()
    {
        var page = new MapPageFixture(keepsResources: true);
        var server = page.Kept("waypoints");
        server.Server["w1"] = JsonNode.Parse(StoredDock)!;
        await page.RenderAsync();
        await page.ClickInLayersAsync("Waypoints", "Dock", "Edit name, position and description");
        return (page, server);
    }

    private static IElement Field(MapPageFixture page, string axis) =>
        page.Cut.FindAll($"{Dialog} .position-field").Single(f => f.TextContent.Trim() == axis).QuerySelector("input")!;

    private static Task TypeAsync(MapPageFixture page, string axis, string text) =>
        page.Cut.InvokeAsync(() => Field(page, axis).InputAsync(new() { Value = text }));

    [Test]
    public async Task A_New_Waypoint_Is_Saved_Where_The_Helm_Typed_It()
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

        await TypeAsync(page, "Latitude", "50 45.5 N");
        await TypeAsync(page, "Longitude", "1 17,25 W");
        await Assert.That(page.Cut.Find(".position-reading").TextContent.Trim()).StartsWith("50°45.500'N 001°17.250'W");
        await page.ClickAsync("Save", Dialog);

        await Assert.That((saved!.Latitude, saved.Longitude)).IsEqualTo((50 + 45.5 / 60, -(1 + 17.25 / 60)));
    }

    [Test]
    public async Task The_Offset_Follows_The_Boat_And_Goes_With_Its_Fix()
    {
        var (page, _) = await EditDockAsync();
        await using var _1 = page;
        Task FixAsync(string lat) => page.ReceiveAsync("vessels.self",
            ("navigation.position", $$"""{"latitude":{{lat}},"longitude":8}"""));
        string Reading() => page.Cut.Find(".position-reading").TextContent;
        await TypeAsync(page, "Latitude", "48 N");
        await TypeAsync(page, "Longitude", "8 E");
        await Assert.That(Reading()).DoesNotContain("boat");

        await FixAsync("47.99");
        await page.Until(() => Reading().Contains("0.60 nm N of the boat"));
        page.Time.Advance(TimeSpan.FromSeconds(1));
        await FixAsync("48.01");
        await page.Until(() => Reading().Contains("0.60 nm S of the boat"));

        // No fix any more: no distance from where the boat was.
        page.Time.Advance(InstrumentFreshness.PositionStaleAfter + TimeSpan.FromSeconds(1));
        await page.Until(() => !Reading().Contains("boat"));
        await Assert.That(Reading()).Contains("48°00.000'N 008°00.000'E");
    }

    [Test]
    public async Task A_Position_That_Cannot_Be_Read_Is_Not_Saved_And_The_Dialog_Says_Why()
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;

        await TypeAsync(page, "Latitude", "91, 3.5");

        await Assert.That(page.Cut.Find(".position-refused").TextContent.Trim()).IsEqualTo("Latitude goes up to 90°, longitude up to 180°");
        await Assert.That(Field(page, "Latitude").ClassList).Contains("is-invalid");
        await Assert.That(page.Cut.Find($"{Dialog} .dialog-actions button.active").HasAttribute("disabled")).IsTrue();
        await Assert.That(server.Writes).IsEqualTo(0);
    }

    [Test]
    public async Task A_Pair_Typed_In_One_Field_Is_Divided_When_The_Helm_Leaves_It_And_Moves_The_Waypoint()
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;

        await TypeAsync(page, "Latitude", "47.6375, -3.5");
        await Assert.That(Field(page, "Longitude").GetAttribute("value")).IsEqualTo("003°30.000'W");
        await page.Cut.InvokeAsync(() => Field(page, "Latitude").ChangeAsync(new() { Value = "47.6375, -3.5" }));
        await Assert.That(Field(page, "Latitude").GetAttribute("value")).IsEqualTo("47°38.250'N");
        await page.ClickAsync("Save", Dialog);

        var (_, sent) = server.Sent.Single();
        await Assert.That(sent["feature"]!["geometry"]!.ToJsonString()).IsEqualTo("""{"type":"Point","coordinates":[-3.5,47.6375]}""");
        await Assert.That(sent["name"]!.GetValue<string>()).IsEqualTo("Dock");
    }

    [Test]
    [Arguments("Latitude", "10 N", "[8.123456789,10]")]
    [Arguments("Latitude", "10 N, 20 E", "[20,10]")]
    public async Task A_Waypoint_Moved_On_Another_Plotter_Is_Moved_Only_After_The_Helm_Was_Told(string axis, string text, string sent)
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;
        server.Server["w1"]!["feature"]!["geometry"]!["coordinates"] = new JsonArray(9, 47.5);
        await EnterAsync(page, "Waypoint name", "Pier");
        await TypeAsync(page, axis, text);

        await page.ClickAsync("Save", Dialog);
        await Assert.That(server.Writes).IsEqualTo(0);
        await Assert.That(page.Told).Contains(m =>
            m.Contains("another plotter moved it to 47°30.000'N 009°00.000'E. Save again to move it to 10°00.000'N"));

        await page.ClickAsync("Save", Dialog);
        await Assert.That(server.Sent.Single().Body["feature"]!["geometry"]!["coordinates"]!.ToJsonString()).IsEqualTo(sent);
        await Assert.That(page.Cut.FindAll(Dialog)).IsEmpty();
    }

    [Test]
    public async Task A_Waypoint_Put_Back_After_The_Helm_Was_Told_Is_Told_Again()
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;
        void MoveElsewhere(double lon, double lat) =>
            server.Server["w1"]!["feature"]!["geometry"]!["coordinates"] = new JsonArray(lon, lat);
        await TypeAsync(page, "Latitude", "10 N");
        MoveElsewhere(9, 47.5);
        await page.ClickAsync("Save", Dialog);

        // To where it was when the dialog opened.
        MoveElsewhere(8.123456789, 47.987654321);
        await page.ClickAsync("Save", Dialog);
        await Assert.That(server.Writes).IsEqualTo(0);
        await Assert.That(page.Told).Contains(m => m.Contains("another plotter moved it to 47°59.259'N 008°07.407'E"));

        await page.ClickAsync("Save", Dialog);
        await Assert.That(server.Writes).IsEqualTo(1);
    }

    [Test]
    public async Task A_New_Name_Leaves_A_Position_From_Another_Plotter()
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;
        server.Server["w1"]!["feature"]!["geometry"]!["coordinates"] = new JsonArray(9, 47.5);
        await EnterAsync(page, "Waypoint name", "Pier");
        await page.ClickAsync("Save", Dialog);
        await Assert.That(server.Sent.Single().Body["feature"]!["geometry"]!["coordinates"]!.ToJsonString()).IsEqualTo("[9,47.5]");
    }

    [Test]
    public async Task A_Move_Whose_Answer_Was_Lost_Is_Not_Taken_For_Another_Plotters()
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;
        await TypeAsync(page, "Latitude", "10 N");
        server.BeforeAnswer = () => throw new HttpRequestException("connection lost");
        await page.ClickAsync("Save", Dialog);
        server.BeforeAnswer = null;

        await TypeAsync(page, "Latitude", "11 N");
        await page.ClickAsync("Save", Dialog);

        await Assert.That(server.Server["w1"]!["feature"]!["geometry"]!["coordinates"]!.ToJsonString()).IsEqualTo("[8.123456789,11]");
        await Assert.That(page.Cut.FindAll(Dialog)).IsEmpty();
    }

    [Test]
    public async Task A_New_Name_Leaves_The_Position_To_The_Last_Digit_Also_After_Looking_At_Every_Format()
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;
        string stored = server.Server["w1"]!["feature"]!["geometry"]!.ToJsonString();

        foreach (string format in new[] { "DMS", "DD", "DDM" }) await page.Cut.ChooseAsync(format, Dialog);
        await EnterAsync(page, "Waypoint name", "Pier");
        await page.ClickAsync("Save", Dialog);

        var (_, sent) = server.Sent.Single();
        await Assert.That(sent["feature"]!["geometry"]!.ToJsonString()).IsEqualTo(stored);
        await Assert.That(page.Settings.PositionFormat).IsEqualTo(CoordinateFormat.Ddm);
    }

    [Test]
    public async Task The_Paste_Button_Takes_A_Whole_Position_Unless_The_Helm_Typed_Meanwhile()
    {
        await using var page = new MapPageFixture(keepsResources: true);
        page.Kept("waypoints").Server["w1"] = JsonNode.Parse(StoredDock)!;
        var clipboard = page.JSInterop.SetupModule("./js/platform/clipboard.js");
        clipboard.Mode = JSRuntimeMode.Loose;
        clipboard.Setup<bool>("canReadText").SetResult(true);
        var read = clipboard.Setup<string>("readText");
        await page.RenderAsync();
        await page.ClickInLayersAsync("Waypoints", "Dock", "Edit name, position and description");
        await page.Until(() => page.Cut.FindAll(".position-paste").Count == 1);

        var late = page.ClickAsync("Paste", Dialog);
        await TypeAsync(page, "Latitude", "10 N");
        await page.Cut.InvokeAsync(() => read.SetResult("47 38.25 N 3 30 W"));
        await late;
        await Assert.That(Field(page, "Latitude").GetAttribute("value")).IsEqualTo("10 N");

        await page.ClickAsync("Paste", Dialog);
        await Assert.That((Field(page, "Latitude").GetAttribute("value"), Field(page, "Longitude").GetAttribute("value")))
            .IsEqualTo(("47°38.250'N", "003°30.000'W"));

        read.SetResult(null!);
        await page.ClickAsync("Paste", Dialog);
        await Assert.That(page.Told).Contains(m => m.StartsWith("Nothing pasted."));
        await Assert.That(clipboard.Invocations["focusUnlessMovedOn"].Count).IsEqualTo(1);
        await Assert.That(Field(page, "Latitude").GetAttribute("value")).IsEqualTo("47°38.250'N");

        read.SetResult(" ");
        await page.ClickAsync("Paste", Dialog);
        await Assert.That(page.Told).Contains("There is no text on the clipboard");
        await Assert.That(Field(page, "Latitude").GetAttribute("value")).IsEqualTo("47°38.250'N");
    }

    [Test]
    public async Task The_Browsers_Paste_Is_Divided_At_Once_But_Not_What_Is_Typed_After_One_That_Put_Nothing_There()
    {
        var (page, _) = await EditDockAsync();
        await using var _1 = page;
        // The browser raises both in one go.
        await page.Cut.InvokeAsync(() =>
        {
            _ = Field(page, "Latitude").PasteAsync(new());
            _ = Field(page, "Latitude").InputAsync(new() { Value = "47.6375, -3.5" });
        });
        await Assert.That(Field(page, "Latitude").GetAttribute("value")).IsEqualTo("47°38.250'N");

        await page.Cut.InvokeAsync(() => Field(page, "Latitude").PasteAsync(new()));
        await TypeAsync(page, "Latitude", "48.5, -4");
        await Assert.That(Field(page, "Latitude").GetAttribute("value")).IsEqualTo("48.5, -4");
    }

    [Test]
    public async Task A_Read_That_Takes_Long_Says_Why_And_Is_Asked_For_Once()
    {
        var (page, clipboard, read) = await NewWaypointWithClipboardAsync();
        await using var _ = page;
        string Reading() => page.Cut.Find("#position-reading").TextContent.Trim();
        string before = Reading();

        var first = page.ClickAsync("Paste", Dialog);
        await page.ClickAsync("Paste", Dialog);
        await Assert.That(Reading()).IsEqualTo(before);
        page.Time.Advance(TimeSpan.FromMilliseconds(300));
        await page.Until(() => Reading() == "If your browser shows a small Paste button, press it.");
        await page.Cut.InvokeAsync(() => read.SetResult("10 N 20 E"));
        await first;

        await Assert.That(clipboard.Invocations["readText"].Count).IsEqualTo(1);
        await Assert.That(Field(page, "Latitude").GetAttribute("value")).IsEqualTo("10°00.000'N");
    }

    [Test]
    [Arguments("Waypoint name")]
    [Arguments("Waypoint description")]
    public async Task What_Is_Typed_While_The_Clipboard_Is_Asked_For_Stays(string into)
    {
        var (page, _, read) = await NewWaypointWithClipboardAsync();
        await using var _1 = page;

        var late = page.ClickAsync("Paste", Dialog);
        await EnterAsync(page, into, "Mine");
        await page.Cut.InvokeAsync(() => read.SetResult(SharedMob));
        await late;

        await Assert.That(page.Cut.Find($"[aria-label='{into}']").GetAttribute("value")).IsEqualTo("Mine");
    }

    [Test]
    public async Task A_Read_That_Ends_After_The_Dialog_Says_Nothing()
    {
        var (page, clipboard, read) = await NewWaypointWithClipboardAsync();
        await using var _ = page;

        var late = page.ClickAsync("Paste", Dialog);
        await page.ClickAsync("Cancel", Dialog);
        await page.Cut.InvokeAsync(() => read.SetResult(null!));
        await late;

        await Assert.That(page.Told).IsEmpty();
        await Assert.That(clipboard.Invocations["focusUnlessMovedOn"]).IsEmpty();
    }

    // The dialog for a new waypoint, with a clipboard that answers when told.
    private static async Task<(MapPageFixture Page, BunitJSModuleInterop Clipboard, JSRuntimeInvocationHandler<string> Read)>
        NewWaypointWithClipboardAsync()
    {
        var page = new MapPageFixture();
        var clipboard = page.JSInterop.SetupModule("./js/platform/clipboard.js");
        clipboard.Mode = JSRuntimeMode.Loose;
        clipboard.Setup<bool>("canReadText").SetResult(true);
        var read = clipboard.Setup<string>("readText");
        await page.RenderAsync();
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Create Waypoint");
        await page.Until(() => page.Cut.FindAll(".position-paste").Count == 1);
        return (page, clipboard, read);
    }

    [Test]
    public async Task An_Edit_Says_That_A_Paste_Into_The_Name_Moves_It()
    {
        var (page, _) = await EditDockAsync();
        await using var _1 = page;

        await PasteNameAsync(page, SharedMob);

        await Assert.That(page.Told).Contains("Position taken from the shared text: Save moves the waypoint there");
        await Assert.That(Field(page, "Latitude").GetAttribute("value")).IsEqualTo("26°30.000'N");
    }

    [Test]
    public async Task A_Feature_Pasted_Into_The_Name_That_Cannot_Be_Read_Is_Not_Made_The_Name()
    {
        var (page, _) = await EditDockAsync();
        await using var _1 = page;

        await PasteNameAsync(page, SharedMob[..^3]);

        await Assert.That(page.Told).Contains("This is not a shared waypoint or note with a position");
        await Assert.That(page.Cut.Find("[aria-label='Waypoint name']").GetAttribute("value")).IsEqualTo("Dock");
    }

    // The browser raises both in one go.
    private static Task PasteNameAsync(MapPageFixture page, string text) => page.Cut.InvokeAsync(() =>
    {
        _ = page.Cut.Find("[aria-label='Waypoint name']").PasteAsync(new());
        _ = page.Cut.Find("[aria-label='Waypoint name']").InputAsync(new() { Value = text });
    });

    private const string SharedMob = """
        Anna: {
          "type": "Feature",
          "geometry": { "type": "Point", "coordinates": [-77.25, 26.5] },
          "properties": { "name": "MOB 12:58", "description": "Red jacket" }
        }
        """;

    [Test]
    [Arguments("Latitude")]
    [Arguments("Longitude")]
    [Arguments("Waypoint name")]
    [Arguments("the Paste button")]
    public async Task A_Shared_Pin_Pasted_Anywhere_Fills_The_Dialog_And_Saves_A_Plain_Waypoint(string into)
    {
        await using var page = new MapPageFixture();
        var clipboard = page.JSInterop.SetupModule("./js/platform/clipboard.js");
        clipboard.Mode = JSRuntimeMode.Loose;
        clipboard.Setup<bool>("canReadText").SetResult(true);
        clipboard.Setup<string>("readText").SetResult(SharedMob);
        NewWaypoint? saved = null;
        page.Waypoints.CreateHook = wp =>
        {
            saved = wp;
            return ResourceWriteResult<SignalkWaypoint>.Stored(new() { Id = wp.Id, Name = wp.Name, Latitude = wp.Latitude, Longitude = wp.Longitude });
        };
        await page.RenderAsync();
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Create Waypoint");

        if (into == "the Paste button") await page.ClickAsync("Paste", Dialog);
        else
        {
            var field = () => into == "Waypoint name" ? page.Cut.Find("[aria-label='Waypoint name']") : Field(page, into);
            // The browser raises both in one go.
            await page.Cut.InvokeAsync(() =>
            {
                _ = field().PasteAsync(new());
                _ = field().InputAsync(new() { Value = SharedMob });
            });
        }
        await page.ClickAsync("Save", Dialog);

        await Assert.That((saved!.Name, saved.Description, saved.Latitude, saved.Longitude))
            .IsEqualTo(("MOB 12:58", "Red jacket", 26.5, -77.25));
    }

    [Test]
    public async Task A_Pasted_Feature_That_Cannot_Be_Used_Changes_Nothing()
    {
        var (page, _) = await EditDockAsync();
        await using var _1 = page;

        await page.Cut.InvokeAsync(() =>
        {
            _ = Field(page, "Latitude").PasteAsync(new());
            _ = Field(page, "Latitude").InputAsync(new() { Value = """{"type":"Feature"}""" });
        });

        await Assert.That(page.Told).Contains("This is not a shared waypoint or note with a position");
        await Assert.That((Field(page, "Latitude").GetAttribute("value"), Field(page, "Longitude").GetAttribute("value")))
            .IsEqualTo(("47°59.259'N", "008°07.407'E"));
    }

    [Test]
    public async Task The_Dialog_Says_When_Only_A_Half_Was_Read()
    {
        var (page, _) = await EditDockAsync();
        await using var _1 = page;
        await TypeAsync(page, "Longitude", "7 30");
        await Assert.That(page.Cut.Find("#position-reading").TextContent).IsEqualTo("Read as longitude: 47°59.259'N 007°30.000'E");
    }

    [Test]
    public async Task A_Note_Has_No_Position_To_Enter()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add Note");
        await Assert.That(page.Cut.FindAll(".position-entry")).IsEmpty();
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
        await page.ClickInLayersAsync("Waypoints", "Buoy", "Edit name, position and description");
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
        await page.Until(() => page.Cut.FindAll("button[title='Edit name, position and description'], button[title='Delete waypoint']").Count == 0);
        await Assert.That(page.Cut.FindAll("button[title='Center the map on this waypoint']")).Count().IsEqualTo(1);
    }

    [Test]
    public async Task A_Waypoint_That_Is_A_Mob_One_By_Now_Is_Not_Edited_Although_The_Page_Still_Has_The_Old_One()
    {
        var page = new MapPageFixture(keepsResources: true);
        await using var _ = page;
        page.Kept("waypoints").Server["w1"] = JsonNode.Parse(StoredDock)!;
        await page.RenderAsync();
        var mob = JsonNode.Parse(StoredDock)!;
        mob["feature"]!["properties"]!["isMob"] = true;

        // The page takes the change up a moment after the store.
        await page.Cut.InvokeAsync(() =>
        {
            page.Resources.HandleResourceDelta("waypoints", "w1", JsonSerializer.SerializeToElement(mob));
            page.Cut.Instance.WaypointEdit("w1");
        });

        await Assert.That(page.Told).Contains("MOB waypoint 'Dock' cannot be edited (correlation preserved)");
        await Assert.That(page.Cut.FindAll(Dialog)).IsEmpty();
    }

    [Test]
    public async Task A_Waypoint_Deleted_A_Moment_Ago_Still_Opens_As_The_Page_Has_It()
    {
        var page = new MapPageFixture(keepsResources: true);
        await using var _ = page;
        page.Kept("waypoints").Server["w1"] = JsonNode.Parse(StoredDock)!;
        await page.RenderAsync();
        await page.ClickAsync("Layers panel");
        await page.Cut.InvokeAsync(() => page.Cut.FindAll(".section-toggle")
            .Single(h => h.ChildNodes.Any(n => n.TextContent.Trim() == "Waypoints")).ClickAsync(new()));
        const string edit = "button[title='Edit name, position and description']";
        await page.Until(() => page.Cut.FindAll(edit).Count == 1);

        await page.Cut.InvokeAsync(() =>
        {
            var button = page.Cut.Find(edit);
            page.Resources.HandleResourceDelta("waypoints", "w1", JsonDocument.Parse("null").RootElement);
            return button.ClickAsync(new());
        });

        await Assert.That(page.Cut.FindAll(Dialog).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Save_On_A_Waypoint_Nothing_Was_Changed_On_Closes_The_Dialog_Without_A_Write()
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;

        await page.ClickAsync("Save", Dialog);

        await Assert.That(page.Told).Contains("Nothing was changed on the waypoint");
        await Assert.That(page.Cut.FindAll(Dialog)).IsEmpty();
        await Assert.That(server.Writes).IsEqualTo(0);
    }

    [Test]
    public async Task A_Save_That_Breaks_Down_Is_Told_And_Keeps_The_Dialog()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        page.Waypoints.CreateHook = _ => throw new NotSupportedException("no such thing");
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Create Waypoint");
        await EnterAsync(page, "Waypoint name", "Hanko");

        await page.ClickAsync("Save", Dialog);

        await Assert.That(page.Told).Contains("Save waypoint 'Hanko' failed");
        await Assert.That(Entered(page, "Waypoint name")).IsEqualTo("Hanko");
    }

    [Test]
    public async Task A_Save_That_Hangs_Is_Given_Up_With_A_Word_That_It_May_Have_Got_Through()
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;
        server.Gate = new TaskCompletionSource().Task;
        await EnterAsync(page, "Waypoint name", "Pier");
        var save = page.ClickAsync("Save", Dialog);
        await page.Until(() => server.Writes == 1);

        page.Time.Advance(SaveGuard.Limit);
        await save;

        await page.Until(() => page.Told.Contains("No answer to the save. It may have been saved; saving again writes over it"));
        await Assert.That(Entered(page, "Waypoint name")).IsEqualTo("Pier");

        // Put back as it was: the server may have the other name, so it is written.
        server.Gate = Task.CompletedTask;
        await EnterAsync(page, "Waypoint name", "Dock");
        await page.ClickAsync("Save", Dialog);
        await Assert.That(server.Sent[^1].Body["name"]!.GetValue<string>()).IsEqualTo("Dock");
    }

    [Test]
    public async Task An_Answer_That_Comes_As_The_Save_Is_Given_Up_Leaves_The_Dialog_To_The_Helm()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        page.Waypoints.CreateHook = wp =>
        {
            page.Time.Advance(SaveGuard.Limit);
            return ResourceWriteResult<SignalkWaypoint>.Stored(new() { Id = wp.Id, Name = wp.Name, Latitude = wp.Latitude, Longitude = wp.Longitude });
        };
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Create Waypoint");
        await EnterAsync(page, "Waypoint name", "Pier");

        await page.ClickAsync("Save", Dialog);

        await page.Until(() => page.Told.Contains("Saved waypoint 'Pier'"));
        await Assert.That(page.Cut.FindAll(Dialog).Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Refusal_That_Comes_After_The_Dialog_Was_Closed_Offers_Nothing_To_Do_About_It()
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;
        var answer = new TaskCompletionSource();
        page.Answer = async request =>
        {
            await answer.Task;
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        };
        await EnterAsync(page, "Waypoint name", "Pier");
        var save = page.ClickAsync("Save", Dialog);
        await page.ClickAsync("Cancel", Dialog);

        answer.SetResult();
        await save;

        await Assert.That(page.Told).Contains("Save waypoint 'Pier' failed: it is not on the server any more");
    }

    [Test]
    public async Task A_Waypoint_Without_A_Position_That_Is_Gone_Cannot_Be_Made_Anew()
    {
        var page = new MapPageFixture(keepsResources: true);
        await using var _ = page;
        var server = page.Kept("waypoints");
        server.Server["w1"] = JsonNode.Parse("""{"name":"Dock"}""")!;
        await page.RenderAsync();
        await page.Cut.InvokeAsync(() => page.Cut.Instance.WaypointEdit("w1"));
        server.Server.Remove("w1");
        await EnterAsync(page, "Waypoint name", "Pier");

        await page.ClickAsync("Save", Dialog);

        await Assert.That(page.Told).Contains("Save waypoint 'Pier' failed: it is not on the server any more");
    }

    [Test]
    public async Task A_New_Waypoint_Another_Client_Changed_After_A_Lost_Answer_Is_Not_Written_Over()
    {
        await using var page = await new MapPageFixture(keepsResources: true).RenderAsync();
        var server = page.Kept("waypoints");
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Create Waypoint");
        await EnterAsync(page, "Waypoint name", "Wreck");
        server.BeforeAnswer = () => throw new HttpRequestException("connection lost");
        await page.ClickAsync("Save", Dialog);
        server.BeforeAnswer = null;
        server.Server[server.Sent.Single().Id] = JsonNode.Parse(StoredDock)!;

        await page.ClickAsync("Save", Dialog);

        await Assert.That(page.Told).Contains("Save waypoint 'Wreck' failed: it was saved before and changed since; edit that one");
        await Assert.That(server.Writes).IsEqualTo(1);
    }

    [Test]
    [Arguments("Waypoint name", "Mine")]
    [Arguments("Waypoint description", "Deep")]
    public async Task What_Is_Changed_During_A_Save_Keeps_The_Dialog_And_Is_Not_Taken_Back(string field, string text)
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;
        var answer = new TaskCompletionSource();
        server.Gate = answer.Task;
        // A blank name is sent as a default one, and only the description is
        // changed in the other case.
        await EnterAsync(page, field == "Waypoint name" ? "Waypoint name" : "Waypoint description", " ");
        var save = page.ClickAsync("Save", Dialog);
        await page.Until(() => server.Writes == 1);
        await EnterAsync(page, field, text);

        answer.SetResult();
        await save;

        await Assert.That(page.Told).Contains("What you changed while the waypoint was being saved is not saved yet");
        await Assert.That(Entered(page, field)).IsEqualTo(text);
    }

    // One half of the position, or one that cannot be read.
    [Test]
    [Arguments("Latitude", "10 N")]
    [Arguments("Longitude", "10 E")]
    [Arguments("Latitude", "north")]
    public async Task A_Position_Changed_During_A_Save_Keeps_The_Dialog_To_Save_It(string half, string text)
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;
        var answer = new TaskCompletionSource();
        server.Gate = answer.Task;
        await EnterAsync(page, "Waypoint description", "Deep");
        var save = page.ClickAsync("Save", Dialog);
        await page.Until(() => server.Writes == 1);
        await TypeAsync(page, half, text);

        answer.SetResult();
        await save;

        await Assert.That(page.Told).Contains("What you changed while the waypoint was being saved is not saved yet");
        await Assert.That(page.Cut.FindAll(Dialog).Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Save_Answered_After_The_Dialog_Was_Closed_Leaves_The_One_Opened_Since()
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;
        var answer = new TaskCompletionSource();
        server.Gate = answer.Task;
        await EnterAsync(page, "Waypoint description", "Deep");
        var save = page.ClickAsync("Save", Dialog);
        await page.Until(() => server.Writes == 1);
        await page.ClickAsync("Cancel", Dialog);
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add Note");

        answer.SetResult();
        await save;

        await Assert.That(page.Told).Contains("Saved waypoint 'Dock'");
        await Assert.That(Entered(page, "Note title")).IsEqualTo("");
    }

    [Test]
    public async Task A_Name_Left_Blank_Shows_The_One_It_Was_Saved_Under_When_The_Dialog_Stays()
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;
        var answer = new TaskCompletionSource();
        server.Gate = answer.Task;
        await EnterAsync(page, "Waypoint name", " ");
        var save = page.ClickAsync("Save", Dialog);
        await page.Until(() => server.Writes == 1);
        await EnterAsync(page, "Waypoint description", "Deep");

        answer.SetResult();
        await save;

        await Assert.That(Entered(page, "Waypoint name")).IsEqualTo(server.Sent.Single().Body["name"]!.GetValue<string>());
    }

    /// <summary>The helm is told where each of the two places is, also when
    /// one is none.</summary>
    [Test]
    public async Task A_Waypoint_Another_Client_Took_The_Position_Off_Is_Told_As_Moved()
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;
        server.Server["w1"]!.AsObject().Remove("feature");
        await TypeAsync(page, "Latitude", "10 N");
        await page.ClickAsync("Save", Dialog);

        await Assert.That(page.Told).Contains(m => m.Contains("another plotter moved it to ")
            && m.Contains("Save again to move it to 10°00.000'N"));
    }

    [Test]
    public async Task A_Move_Told_After_The_Position_Was_Cleared_Names_None()
    {
        var (page, server) = await EditDockAsync();
        await using var _ = page;
        server.Server["w1"]!["feature"]!["geometry"]!["coordinates"] = new JsonArray(9, 47.5);
        var read = new TaskCompletionSource();
        page.Answer = async request =>
        {
            await read.Task;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(server.Server["w1"]!.ToJsonString()),
            };
        };
        await TypeAsync(page, "Latitude", "10 N");
        var save = page.ClickAsync("Save", Dialog);
        await TypeAsync(page, "Latitude", "");

        read.SetResult();
        await save;

        await Assert.That(page.Told).Contains(m => m.Contains("Save again to move it to --, or cancel"));
    }

    [Test]
    public async Task A_Half_Read_As_A_Latitude_Is_Told_As_That_And_Braces_Pasted_Into_A_Note_Title_Stay_Its_Title()
    {
        var (page, _) = await EditDockAsync();
        await using var _1 = page;
        await TypeAsync(page, "Latitude", "47 38");
        await Assert.That(page.Cut.Find("#position-reading").TextContent).StartsWith("Read as latitude: ");
        await page.ClickAsync("Cancel", Dialog);
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add Note");

        await page.Cut.InvokeAsync(() =>
        {
            _ = page.Cut.Find("[aria-label='Note title']").PasteAsync(new());
            _ = page.Cut.Find("[aria-label='Note title']").InputAsync(new() { Value = SharedMob });
        });

        await Assert.That(Entered(page, "Note title")).IsEqualTo(SharedMob);
    }

    [Test]
    [Arguments("Create Waypoint")]
    [Arguments("Add Note")]
    [Arguments("Add Region")]
    public async Task What_Is_Chosen_From_The_Chart_Menu_Closes_It(string item)
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.OpenContextMenuAsync();

        await page.ClickAsync(item, ".map-context-menu");

        await Assert.That(page.Cut.FindAll(".map-context-menu")).IsEmpty();
        await Assert.That(page.Cut.FindAll(Dialog)).Count().IsEqualTo(1);
    }

    [Test]
    public async Task The_Dialog_Opened_From_A_Popup_Closes_The_Chart_Menu()
    {
        await using var page = new MapPageFixture(keepsResources: true);
        page.Kept("notes").Server["n1"] = JsonNode.Parse("""{"title":"Dock","position":{"latitude":47,"longitude":8}}""")!;
        await page.RenderAsync();
        await page.OpenContextMenuAsync();

        await page.Cut.InvokeAsync(() => page.Cut.Instance.NoteEdit("n1"));

        await Assert.That(page.Cut.FindAll(".map-context-menu")).IsEmpty();
        await Assert.That(page.Cut.FindAll(Dialog)).Count().IsEqualTo(1);
    }

    [Test]
    [Arguments("Create Waypoint", "waypoints", "name", "WPT")]
    [Arguments("Add Note", "notes", "title", "Note")]
    public async Task What_Gets_No_Name_Is_Named_For_The_Time(string item, string type, string field, string word)
    {
        await using var page = await new MapPageFixture(keepsResources: true).RenderAsync();
        await page.OpenContextMenuAsync();
        await page.ClickAsync(item);

        await page.ClickAsync("Save", Dialog);

        await Assert.That((string?)page.Kept(type).Server.Values.Single()[field])
            .IsEqualTo($"{word} {page.Time.GetLocalNow():HH:mm}");
    }

    private static async Task<MapPageFixture> EditingDockAsync()
    {
        var page = new MapPageFixture(keepsResources: true);
        page.Kept("notes").Server["n1"] = JsonNode.Parse("""{"title":"Dock","description":"Shallow","position":{"latitude":47,"longitude":8}}""")!;
        await page.RenderAsync();
        await page.Cut.InvokeAsync(() => page.Cut.Instance.NoteEdit("n1"));
        return page;
    }

    private static string TitleOfDock(MapPageFixture page) => (string)page.Kept("notes").Server["n1"]!["title"]!;

    [Test]
    public async Task A_Title_Taken_Back_After_It_Was_Saved_With_The_Dialog_Still_Open_Is_Written()
    {
        await using var page = await EditingDockAsync();
        var answer = new TaskCompletionSource();
        page.Kept("notes").Gate = answer.Task;
        await EnterAsync(page, "Note title", "Wreck");
        var save = page.ClickAsync("Save", Dialog);
        await page.Until(() => page.Kept("notes").Writes == 1);
        await EnterAsync(page, "Note description", "Deep");
        answer.SetResult();
        await save;

        await EnterAsync(page, "Note title", "Dock");
        await page.ClickAsync("Save", Dialog);

        await Assert.That(TitleOfDock(page)).IsEqualTo("Dock");
    }

    [Test]
    public async Task A_Title_Taken_Back_After_The_Server_Refused_It_Is_Nothing_To_Write()
    {
        await using var page = await EditingDockAsync();
        page.Answer = r => r.Method == HttpMethod.Put
            ? Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden))
            : null;
        await EnterAsync(page, "Note title", "Wreck");
        await page.ClickAsync("Save", Dialog);

        await EnterAsync(page, "Note title", "Dock");
        await page.ClickAsync("Save", Dialog);

        await Assert.That(page.Told.Last()).IsEqualTo("Nothing was changed on the note");
    }

    // A save that breaks down may have reached the server.
    [Test]
    public async Task A_Title_Taken_Back_After_A_Save_That_Broke_Down_Is_Written()
    {
        await using var page = await EditingDockAsync();
        var server = page.Kept("notes");
        server.BeforeAnswer = () => throw new InvalidOperationException("broken");
        await EnterAsync(page, "Note title", "Wreck");
        await page.ClickAsync("Save", Dialog);
        server.BeforeAnswer = null;

        await EnterAsync(page, "Note title", "Dock");
        await page.ClickAsync("Save", Dialog);

        await Assert.That(TitleOfDock(page)).IsEqualTo("Dock");
        await Assert.That(page.Told).DoesNotContain("Nothing was changed on the note");
    }

    [Test]
    public async Task A_Cancelled_Circle_Leaves_The_Chart()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add Region");

        await page.ClickAsync("Cancel", Dialog);

        await Assert.That(page.Log.Last(c => c.Function.EndsWith("CirclePreview")).Function).IsEqualTo("ClearCirclePreview");
    }

    [Test]
    public async Task The_Dialog_Of_A_Polygon_Stays_While_The_Helm_Keeps_The_Edit_That_Is_Open()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add Region");
        await page.Cut.ChooseAsync("Polygon", Dialog);
        await AddAsync(page, "Route");
        await page.TapChartAsync(200, 200);
        page.Confirmations.AutoConfirm = false;

        await page.ClickAsync("Start drawing", Dialog);

        await Assert.That(page.Cut.FindAll(Dialog)).Count().IsEqualTo(1);
        await Assert.That(page.Layers.Edit.GetPolygonEditCoords()).IsNull();
        await Assert.That(page.Layers.Edit.GetEditRouteState()!.Coords.Length).IsEqualTo(1);
    }
}
