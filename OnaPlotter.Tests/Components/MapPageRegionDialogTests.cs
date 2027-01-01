using System.Text.Json.Nodes;
using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Tests.Services.Resources;

namespace OnaPlotter.Tests.Components;

/// <summary>The save of a round region from its dialog. How the dialog opens,
/// and a save whose answer is lost, are in MapPagePinDialogTests; a drawn region
/// is in MapPageEditTests.</summary>
public class MapPageRegionDialogTests
{
    private const string Dialog = ".waypoint-dialog";
    private const string NotSavedYet = "What you changed while the region was being saved is not saved yet";

    private static async Task<(MapPageFixture Page, FakeResourceServer Regions)> OpenAsync(string title)
    {
        var page = new MapPageFixture(keepsResources: true);
        page.Kept("regions").Server["g1"] = JsonNode.Parse(
            """{"name":"Reef","feature":{"type":"Feature","properties":{},"geometry":{"type":"Polygon","coordinates":[[[8,47],[8.1,47],[8.1,47.1],[8,47]]]}}}""")!;
        await page.RenderAsync();
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add Region");
        await EnterAsync(page, "Region title", title);
        return (page, page.Kept("regions"));
    }

    private static Task EnterAsync(MapPageFixture page, string label, string value) =>
        page.Cut.InvokeAsync(() => page.Cut.Find($"[aria-label='{label}']").InputAsync(new() { Value = value }));

    private static string? Title(MapPageFixture page) =>
        page.Cut.FindAll($"{Dialog} [aria-label='Region title']").SingleOrDefault()?.GetAttribute("value");

    [Test]
    public async Task Without_A_Title_It_Is_Named_After_The_Time()
    {
        var (page, regions) = await OpenAsync(" ");
        await using var _ = page;

        await page.ClickAsync("Save", Dialog);

        string name = $"Region {page.Time.GetLocalNow():HH:mm}";
        await Assert.That(regions.Sent.Single().Body["name"]!.GetValue<string>()).IsEqualTo(name);
        await Assert.That(page.Told).IsEquivalentTo([$"Saved region '{name}'"]);
        await Assert.That(Title(page)).IsNull();
    }

    [Test]
    [Arguments("Circle", "Cancel|Save")]
    [Arguments("Polygon", "Cancel|Start drawing")]
    public async Task The_Dialogs_Buttons_Start_With_Cancel(string shape, string buttons)
    {
        var (page, _) = await OpenAsync("Rock");
        await using var _1 = page;

        await page.ClickAsync(shape, Dialog);

        await Assert.That(await page.Cut.InvokeAsync(() => string.Join("|",
            page.Cut.FindAll(".dialog-actions button").Select(b => b.TextContent.Trim())))).IsEqualTo(buttons);
    }

    [Test]
    public async Task The_Picked_Shape_Is_The_Selected_One()
    {
        var (page, _) = await OpenAsync("Rock");
        await using var _1 = page;

        await page.ClickAsync("Polygon", Dialog);

        await Assert.That(await page.Cut.InvokeAsync(() => page.Cut.FindAll($"{Dialog} [role=tab]")
            .Select(t => (t.TextContent, t.GetAttribute("aria-selected")!)).ToArray()))
            .IsEquivalentTo([("Circle", "false"), ("Polygon", "true")]);
    }

    [Test]
    public async Task Saved_While_The_Regions_Are_Hidden_It_Is_Not_On_The_Chart_And_The_Helm_Is_Told()
    {
        var (page, _) = await OpenAsync("Rock");
        await using var _1 = page;
        await page.ClickAsync("Layers panel");
        await page.Cut.InvokeAsync(() => page.Cut.Find(".section-header-toggle input").ChangeAsync(new() { Value = false }));
        int added = page.Calls["AddRegion"];

        await page.ClickAsync("Save", Dialog);

        await Assert.That(page.Told).IsEquivalentTo(["Saved region 'Rock'; regions are hidden on the chart"]);
        await page.Until(() => page.Cut.FindComponent<LayersPanel>().Instance.LoadedRegions.Count == 2);
        await Assert.That(page.Calls["AddRegion"]).IsEqualTo(added);
    }

    [Test]
    [Arguments("title", "Wreck")]
    [Arguments("description", "Rock")]
    [Arguments("radius", "Rock")]
    [Arguments("hazard", "Rock")]
    public async Task What_Is_Changed_While_It_Is_Saved_Keeps_The_Dialog_Open_For_The_Next_Save(string changed, string name)
    {
        var (page, regions) = await OpenAsync("Rock");
        await using var _ = page;
        var answer = new TaskCompletionSource();
        regions.Gate = answer.Task;
        var saving = page.ClickAsync("Save", Dialog);
        await page.Until(() => regions.Writes == 1);

        await (changed switch
        {
            "title" => EnterAsync(page, "Region title", "Wreck"),
            "description" => EnterAsync(page, "Region description", "Steep"),
            "radius" => page.ClickAsync("500 m", Dialog),
            _ => page.Cut.InvokeAsync(() => page.Cut.Find($"{Dialog} input[type=checkbox]").ChangeAsync(new() { Value = true })),
        });
        answer.SetResult();
        await saving;
        await Assert.That(page.Told).IsEquivalentTo(["Saved region 'Rock'", NotSavedYet]);
        await Assert.That(Title(page)).IsEqualTo(name);
        await page.ClickAsync("Save", Dialog);

        await Assert.That(Title(page)).IsNull();
        await Assert.That(regions.Sent[1].Id).IsEqualTo(regions.Sent[0].Id);
        await Assert.That(regions.Sent[1].Body.ToJsonString()).IsNotEqualTo(regions.Sent[0].Body.ToJsonString());
    }

    // Otherwise the next save would give it the name of another minute.
    [Test]
    public async Task The_Name_It_Was_Saved_Under_Stays_For_The_Next_Save()
    {
        var (page, regions) = await OpenAsync("");
        await using var _ = page;
        string name = $"Region {page.Time.GetLocalNow():HH:mm}";
        var answer = new TaskCompletionSource();
        regions.Gate = answer.Task;
        var saving = page.ClickAsync("Save", Dialog);
        await page.Until(() => regions.Writes == 1);
        await EnterAsync(page, "Region description", "Steep");
        answer.SetResult();
        await saving;
        page.Time.Advance(TimeSpan.FromMinutes(2));

        await page.ClickAsync("Save", Dialog);

        await Assert.That(regions.Sent.Select(s => s.Body["name"]!.GetValue<string>())).IsEquivalentTo([name, name]);
    }

    [Test]
    public async Task A_Save_That_Breaks_Is_Told_Of_And_Keeps_The_Dialog()
    {
        var (page, regions) = await OpenAsync("Rock");
        await using var _ = page;
        regions.BeforeAnswer = () => throw new IOException("the stream broke");

        await page.ClickAsync("Save", Dialog);

        await Assert.That(page.Toasts.Active.Single().Level).IsEqualTo(ToastLevel.Error);
        await Assert.That(page.Told.Single()).StartsWith("Save region 'Rock'");
        await Assert.That(Title(page)).IsEqualTo("Rock");
    }

    // It is stored, but its answer was given up a moment before: the helm was
    // told to save again.
    [Test]
    public async Task A_Save_Stored_As_It_Is_Given_Up_Keeps_The_Dialog()
    {
        var (page, _) = await OpenAsync("Rock");
        await using var _1 = page;
        page.Resources.OnRegionChanged += _ => page.Time.Advance(SaveGuard.Limit);

        await page.ClickAsync("Save", Dialog);

        await Assert.That(page.Told).Contains(m => m.StartsWith("No answer to the save of the region"));
        await Assert.That(Title(page)).IsEqualTo("Rock");
    }
}
