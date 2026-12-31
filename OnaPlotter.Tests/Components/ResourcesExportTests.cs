using System.Text.Json.Nodes;
using Bunit;
using Microsoft.JSInterop;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Tests.Services.Resources;
using Fixture = OnaPlotter.Tests.Components.ResourcesPageTests.Fixture;

namespace OnaPlotter.Tests.Components;

/// <summary>Export and Share of the Resources page: what is asked, what leaves
/// the app and what the helm is told.</summary>
public class ResourcesExportTests
{
    private static readonly double[][] Ring = [[47, 8], [47.1, 8], [47.1, 8.1], [47, 8]];

    [Test]
    [Arguments("Routes", "route 'Passage'", "Passage", "GPX", "gpx", "<rtept")]
    [Arguments("Routes", "route 'Passage'", "Passage", "GeoJSON", "geojson", "\"LineString\"")]
    [Arguments("Waypoints", "waypoint 'Buoy 7'", "Buoy 7", "GPX", "gpx", "<wpt lat=\"47.400000\" lon=\"8.500000\">")]
    [Arguments("Waypoints", "waypoint 'Buoy 7'", "Buoy 7", "GeoJSON", "geojson", "\"Point\"")]
    [Arguments("Notes", "note 'Fuel'", "Fuel", "GPX", "gpx", "<name>Fuel</name>")]
    [Arguments("Notes", "note 'Fuel'", "Fuel", "GeoJSON", "geojson", "\"Fuel\"")]
    public async Task AnExport_AsksForTheFormat_AndSavesTheResourceUnderItsName(
        string tab, string asked, string name, string format, string extension, string holds)
    {
        using var f = ResourcesPageTests.OneOfEach();
        f.Confirmations.AutoChooseValue = format;
        var cut = await OpenAsync(f, tab);

        ResourcesPageTests.Click(cut, "Export");

        await Assert.That(f.Confirmations.LastMessage).IsEqualTo($"Export {asked} as:");
        var (file, content) = Downloaded(f);
        await Assert.That(file).IsEqualTo($"{name}.{extension}");
        await Assert.That(content).Contains(holds);
        await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo($"Exported '{name}' as {format}");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ARegion_IsExportedAsGeoJson_WithoutAQuestion_AndSaysWhatIsLeftOut(bool partial)
    {
        var regions = new FakeRegionApi();
        regions.Regions.Add(new SignalkRegion
        {
            Id = "g1", Name = "Shoal", OuterRings = [Ring], UnreadOutlines = partial ? ["[]"] : [],
        });
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "", regions: regions);
        var cut = await OpenAsync(f, "Regions");

        ResourcesPageTests.Click(cut, "Export");

        await Assert.That(f.Confirmations.CallCount).IsEqualTo(0);
        var (file, content) = Downloaded(f);
        await Assert.That(file).IsEqualTo("Shoal.geojson");
        await Assert.That(content).Contains("\"Polygon\"");
        string[] told = partial
            ? ["Part of 'Shoal' is not in the export: its data is not valid", "Exported 'Shoal' as GeoJSON"]
            : ["Exported 'Shoal' as GeoJSON"];
        await Assert.That(f.Toasts.Active.Select(t => t.Message)).IsEquivalentTo(told);
    }

    [Test]
    public async Task AnExport_TheHelmCancels_SavesNothing()
    {
        using var f = ResourcesPageTests.OneOfEach();
        var cut = await OpenAsync(f, "Waypoints");

        ResourcesPageTests.Click(cut, "Export");

        await Assert.That(f.Confirmations.CallCount).IsEqualTo(1);
        await Assert.That(f.Files.Invocations["triggerFileDownload"]).IsEmpty();
        await Assert.That(f.Toasts.Active).IsEmpty();
    }

    [Test]
    [Arguments("Export", "Nothing to export - its position or line is missing or not valid.")]
    [Arguments("Share", "Nothing to share - this waypoint has no position.")]
    public async Task AWaypointWithoutAPosition_GivesNoFileAndNoText(string button, string told)
    {
        var waypoints = new FakeWaypointApi();
        waypoints.Waypoints.Add(new SignalkWaypoint { Id = "w1", Name = "Lost" });
        using var f = new Fixture(waypoints, new FakeNoteApi(), "");
        f.Confirmations.AutoChooseValue = "GPX";
        var cut = await OpenAsync(f, "Waypoints");

        ResourcesPageTests.Click(cut, button);

        await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo(told);
        await Assert.That(f.Files.Invocations["triggerFileDownload"]).IsEmpty();
        await Assert.That(f.Files.Invocations["shareOrCopy"]).IsEmpty();
    }

    // Also one the server gave a part of, or gave off the chart.
    [Test]
    [Arguments(null, null)]
    [Arguments(47.4, double.NaN)]
    [Arguments(95.0, 8.5)]
    public async Task ANoteWithoutAPositionOnTheChart_IsNotShared(double? latitude, double? longitude)
    {
        var notes = new FakeNoteApi();
        notes.Notes.Add(new SignalkNote
        {
            Id = "n1", Title = "Fuel",
            Position = latitude is { } lat && longitude is { } lon ? new() { Latitude = lat, Longitude = lon } : null,
        });
        using var f = new Fixture(new FakeWaypointApi(), notes, "");
        var cut = await OpenAsync(f, "Notes");

        ResourcesPageTests.Click(cut, "Share");

        await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo("Nothing to share - this note has no position.");
        await Assert.That(f.Files.Invocations["shareOrCopy"]).IsEmpty();
    }

    [Test]
    [Arguments("Waypoints", "Buoy 7", "\"name\":\"Buoy 7\"")]
    [Arguments("Notes", "Fuel", "\"title\":\"Fuel\"")]
    public async Task AShare_HandsOverTheTextAnotherPlotterReads(string tab, string title, string holds)
    {
        using var f = ResourcesPageTests.OneOfEach();
        f.Files.Setup<string>("shareOrCopy", _ => true).SetResult("copied");
        var cut = await OpenAsync(f, tab);

        ResourcesPageTests.Click(cut, "Share");

        var arguments = f.Files.Invocations["shareOrCopy"].Single().Arguments;
        await Assert.That((string)arguments[0]!).IsEqualTo(title);
        var text = JsonNode.Parse((string)arguments[1]!)!.ToJsonString();
        await Assert.That(text).Contains(holds).And.Contains("[8.5,47.4]").And.Contains("sharedAt");
        await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo("Copied to clipboard");
    }

    [Test]
    public async Task AShare_OfANoteWithoutAName_IsCalledByItsShortId()
    {
        var notes = new FakeNoteApi();
        notes.Notes.Add(new SignalkNote { Id = "33333333-note", Title = " ", Position = new() { Latitude = 47.4, Longitude = 8.5 } });
        using var f = new Fixture(new FakeWaypointApi(), notes, "");
        f.Files.Setup<string>("shareOrCopy", _ => true).SetResult("copied");
        var cut = await OpenAsync(f, "Notes");

        ResourcesPageTests.Click(cut, "Share");

        await Assert.That(f.Files.Invocations["shareOrCopy"].Single().Arguments[0]).IsEqualTo("33333333");
    }

    [Test]
    public async Task ADownloadThatFails_IsToldNotThrown()
    {
        using var f = ResourcesPageTests.OneOfEach();
        f.Confirmations.AutoChooseValue = "GPX";
        f.Files.SetupVoid("triggerFileDownload", _ => true).SetException(new JSException("blocked"));
        var cut = await OpenAsync(f, "Waypoints");

        ResourcesPageTests.Click(cut, "Export");

        await Assert.That(f.Toasts.Active.Single().Level).IsEqualTo(ToastLevel.Error);
        await Assert.That(f.Toasts.Active.Single().Message).StartsWith("Export failed");
    }

    private static async Task<IRenderedComponent<Resources>> OpenAsync(Fixture f, string tab)
    {
        var cut = await f.RenderAsync();
        ResourcesPageTests.OpenTab(cut, tab);
        return cut;
    }

    private static (string Name, string Content) Downloaded(Fixture f)
    {
        var arguments = f.Files.Invocations["triggerFileDownload"].Single().Arguments;
        return ((string)arguments[0]!, (string)arguments[1]!);
    }
}
