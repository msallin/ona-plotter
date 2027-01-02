using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>The wire of the signalk-crows-nest plugin
/// (<see cref="CrowsNestNotesApi"/>).</summary>
public class CrowsNestNotesApiTests
{
    private const string List = """
        {"activecaptain-10377": {"name": " Newport Yacht Club ", "url": "https://activecaptain.garmin.com/10377",
           "position": {"latitude": 41.49, "longitude": -71.32}, "description": "<b>html</b>",
           "properties": {"source": "activecaptain", "sources": ["activecaptain", "openseamap"],
             "attribution": "ActiveCaptain; OpenStreetMap contributors", "plugin": "signalk-crows-nest",
             "crowsNest": {"schemaVersion": 1, "type": "Marina"}}},
         "openseamap-node_1": {"name": "Unnamed boat ramp", "url": "javascript:alert(1)",
           "position": {"latitude": 41.5, "longitude": -71.3},
           "properties": {"source": "openseamap", "plugin": "signalk-crows-nest", "crowsNest": {"type": "BoatRamp"}}},
         "noaa-1": {"name": "Buoy 5", "position": {"latitude": 41.5, "longitude": -71.3},
           "properties": {"source": "noaa", "plugin": "signalk-crows-nest", "crowsNest": {"type": "Navigational"}}},
         "x-2": {"name": "Seaplane base", "position": {"latitude": 41.5, "longitude": -71.3},
           "properties": {"source": "openseamap", "plugin": "signalk-crows-nest", "crowsNest": {"type": "Seaplane"}}},
         "x-3": {"name": "Off the globe", "position": {"latitude": 91, "longitude": -71.3},
           "properties": {"source": "openseamap", "plugin": "signalk-crows-nest", "crowsNest": {"type": "Marina"}}},
         "note-1": {"name": "My note", "position": {"latitude": 41.5, "longitude": -71.3},
           "properties": {"source": "helm"}},
         "x-4": 7}
        """;

    private static (CrowsNestNotesApi Api, List<string> Urls) Build(string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        var urls = new List<string>();
        var http = ApiTestHelpers.JsonClient(request =>
        {
            urls.Add(request.RequestUri!.AbsoluteUri[ApiTestHelpers.TestBase.Length..]);
            return body;
        }, status);
        return (new CrowsNestNotesApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<CrowsNestNotesApi>.Instance), urls);
    }

    [Test]
    public async Task A_List_Has_The_Plugins_Points_Without_The_Navigational_Ones()
    {
        var (api, _) = Build(List);

        var answer = (await api.GetPointsAsync(new GeoBounds(41, -72, 42, -71))).Value!;

        await Assert.That(answer.Points).IsEquivalentTo(
        [
            new CrowsNestPoint("activecaptain-10377", CrowsNestType.Marina, 41.49, -71.32, "Newport Yacht Club",
                "activecaptain,openseamap", "ActiveCaptain; OpenStreetMap contributors",
                "https://activecaptain.garmin.com/10377"),
            new CrowsNestPoint("openseamap-node_1", CrowsNestType.BoatRamp, 41.5, -71.3, null, "openseamap", null, null),
            new CrowsNestPoint("x-2", CrowsNestType.Other, 41.5, -71.3, "Seaplane base", "openseamap", null, null),
        ]);
        // Also the source of what is skipped: it answered.
        await Assert.That(answer.Answered).IsEquivalentTo(["activecaptain", "openseamap", "noaa"]);
        await Assert.That(answer.IsCut).IsFalse();
    }

    [Test]
    public async Task A_List_Is_Cut_At_The_Limit()
    {
        const string Entry = """{"position":{"latitude":1,"longitude":2},"properties":{"source":"s","plugin":"signalk-crows-nest","crowsNest":{"type":"Marina"}}}""";
        var body = new StringBuilder("{");
        for (int i = 0; i <= CrowsNestNotesApi.MaxPoints; i++)
            body.Append(i == 0 ? "" : ",").Append("\"p").Append(i).Append("\":").Append(Entry);
        body.Append(",\"rock\":").Append(Entry.Replace("Marina", "Hazard"));
        var (api, _) = Build(body.Append('}').ToString());

        var answer = (await api.GetPointsAsync(new GeoBounds(0, 0, 1, 1))).Value!;

        // The hazard behind the limit is kept as well.
        await Assert.That(answer.Points.Count).IsEqualTo(CrowsNestNotesApi.MaxPoints + 1);
        await Assert.That(answer.Points[^1].Id).IsEqualTo("rock");
        await Assert.That(answer.IsCut).IsTrue();
    }

    [Test]
    public async Task A_Box_Across_The_Antimeridian_Is_Asked_With_West_Of_East()
    {
        var (api, urls) = Build("{}");

        await api.GetPointsAsync(new GeoBounds(-17.25, 179.9, -16.75, 180.4));
        await api.GetDetailAsync("openseamap-way_4");

        await Assert.That(urls).IsEquivalentTo(
        [
            "/signalk/v2/api/resources/notes?provider=signalk-crows-nest&bbox=%5B179.9%2C-17.25%2C-179.6%2C-16.75%5D",
            "/signalk/v2/api/resources/notes/openseamap-way_4?provider=signalk-crows-nest",
        ]);
    }

    [Test]
    [Arguments("""["resources-provider","signalk-crows-nest"]""", HttpStatusCode.OK, true)]
    [Arguments("[]", HttpStatusCode.OK, false)]
    [Arguments("", HttpStatusCode.NotFound, false)]
    public async Task The_Providers_Tell_Whether_The_Plugin_Is_There(string body, HttpStatusCode status, bool present)
    {
        var (api, urls) = Build(body, status);

        var result = await api.IsPresentAsync();

        await Assert.That(result.Success).IsTrue();
        await Assert.That(result.Value).IsEqualTo(present);
        await Assert.That(urls.Single()).IsEqualTo("/signalk/v2/api/resources/notes/_providers");
    }

    [Test]
    [Arguments("", HttpStatusCode.Unauthorized)]
    [Arguments("""{"not":"a list"}""", HttpStatusCode.OK)]
    public async Task A_Refusal_Or_An_Odd_Body_Tells_Nothing(string body, HttpStatusCode status)
    {
        var (api, _) = Build(body, status);

        await Assert.That((await api.IsPresentAsync()).Success).IsFalse();
    }

    private const string Detail = """
        {"name": "Newport Yacht Club", "properties": {"plugin": "signalk-crows-nest", "crowsNest": {"schemaVersion": 1,
          "type": "Marina", "sections": [
            {"id": "dockage", "title": "Dockage", "items": [
              {"label": "Maximum LOA", "value": 150, "kind": "measure", "unit": "Foot"},
              {"label": "Docks", "value": false, "kind": "flag"},
              {"label": "Website", "value": "https://nyc.example", "kind": "link"},
              {"label": "Stars", "value": 4.5, "kind": "rating"},
              {"label": "Slips", "value": 12, "kind": "count"},
              {"label": "Water", "value": "Yes", "kind": "availability"},
              {"label": "Notes", "value": "a\nb", "kind": "note"},
              {"label": "Odd", "value": "x", "kind": "colour"},
              {"label": "List", "value": [1]},
              {"label": "Nothing", "value": null},
              {"label": "Blank", "value": " "},
              {"value": 1}]},
            {"id": "empty", "title": "Empty", "items": []}]}}}
        """;

    [Test]
    public async Task The_Details_Have_Each_Kind_And_No_Value_That_Is_None()
    {
        var (api, _) = Build(Detail);

        var detail = (await api.GetDetailAsync("a")).Value!;

        await Assert.That(detail.IsNewer).IsFalse();
        var section = detail.Sections.Single();
        await Assert.That(section.Title).IsEqualTo("Dockage");
        await Assert.That(section.Items).IsEquivalentTo(
        [
            new CrowsNestItem("Maximum LOA", CrowsNestItemKind.Measure, null, 150, null, "Foot"),
            new CrowsNestItem("Docks", CrowsNestItemKind.Flag, null, null, false, null),
            new CrowsNestItem("Website", CrowsNestItemKind.Link, "https://nyc.example", null, null, null),
            new CrowsNestItem("Stars", CrowsNestItemKind.Rating, null, 4.5, null, null),
            new CrowsNestItem("Slips", CrowsNestItemKind.Count, null, 12, null, null),
            new CrowsNestItem("Water", CrowsNestItemKind.Availability, "Yes", null, null, null),
            new CrowsNestItem("Notes", CrowsNestItemKind.Note, "a\nb", null, null, null),
            new CrowsNestItem("Odd", CrowsNestItemKind.Text, "x", null, null, null),
        ]);
    }

    [Test]
    public async Task The_Details_Of_A_Newer_Schema_Are_Not_Read()
    {
        var detail = CrowsNestNotesApi.ParseDetail(JsonDocument.Parse(
            """{"properties": {"crowsNest": {"schemaVersion": 2, "sections": [{"items": [{"label": "a", "value": 1}]}]}}}""")
            .RootElement);

        await Assert.That(detail.IsNewer).IsTrue();
        await Assert.That(detail.Sections).IsEmpty();
    }
}
