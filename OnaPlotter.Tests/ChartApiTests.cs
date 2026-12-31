using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the charts-endpoint parsing + relative-URL resolution + the
/// built-in OSM / OpenSeaMap prefix. ChartApi prepends the synthetic
/// charts from <see cref="BuiltInCharts.All"/> so the helm always has
/// a basemap available even when the SignalK server is unreachable
/// or hasn't published charts yet. Each test below filters the
/// returned list to the SK-server-derived charts (those whose
/// identifier is NOT one of the built-ins) so the parsing assertions
/// stay focused on what ChartApi did with the JSON.
/// </summary>
public class ChartApiTests
{
    /// <summary>Returns only the charts that came from the SK server
    /// payload, dropping the always-prefixed built-in OSM / OpenSeaMap
    /// entries. Equivalent of calling <see cref="ChartApi.GetAllAsync"/>
    /// before built-ins were added; the test assertions are mostly
    /// unchanged from that era.</summary>
    private static List<SignalkChart> SkOnly(IEnumerable<SignalkChart> all)
        => all.Where(c => !BuiltInCharts.IsBuiltIn(c.Identifier)).ToList();

    [Test]
    public async Task GetAllAsync_AlwaysPrefixesBuiltIns()
    {
        // The built-in OSM + OpenSeaMap charts come first regardless
        // of what the SK server publishes. Pin the prefix order so
        // the Layers panel's "basemap on top" convention stays stable
        // and the chart-order persistence treats built-ins as the
        // baseline z-stack.
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => "{}"));
        var charts = await api.GetAllAsync();

        await Assert.That(charts.Count).IsGreaterThanOrEqualTo(2);
        await Assert.That(charts[0].Identifier).IsEqualTo(BuiltInCharts.OsmIdentifier);
        await Assert.That(charts[1].Identifier).IsEqualTo(BuiltInCharts.OpenSeaMapIdentifier);
        // Built-ins always carry their internet URLs, not anything
        // SK-derived.
        await Assert.That(charts[0].GetTileUrl()).Contains("tile.openstreetmap.org");
        await Assert.That(charts[1].GetTileUrl()).Contains("tiles.openseamap.org");
    }

    [Test]
    public async Task GetAllAsync_Parses_Dict_Keyed_By_Identifier()
    {
        // SignalK returns charts as an object keyed by identifier; the
        // nested payload has name / tilemapUrl / etc. Shape here matches
        // what openplotter + signalk-charts-provider emits.
        var body = """
        {
            "openseamap-from-server": {
                "identifier": "openseamap-from-server",
                "name": "OpenSeaMap (server)",
                "tilemapUrl": "https://tiles.openseamap.org/seamark/{z}/{x}/{y}.png",
                "minzoom": 3,
                "maxzoom": 18,
                "bounds": [-180, -85, 180, 85]
            },
            "noaa": {
                "name": "NOAA RNC",
                "tilemapUrl": "/signalk/chart-tiles/noaa/{z}/{x}/{y}"
            }
        }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = ApiTestHelpers.ChartApi(http);

        var skCharts = SkOnly(await api.GetAllAsync());

        await Assert.That(skCharts.Count).IsEqualTo(2);
        var osm = skCharts.First(c => c.Identifier == "openseamap-from-server");
        await Assert.That(osm.Name).IsEqualTo("OpenSeaMap (server)");
        await Assert.That(osm.MinZoom).IsEqualTo(3);
        await Assert.That(osm.MaxZoom).IsEqualTo(18);
    }

    [Test]
    public async Task GetAllAsync_Drops_Server_Charts_With_A_Built_In_Id()
    {
        // A server chart claiming "osm" (by its identifier or, without
        // one, its key) is not listed: the id names the built-in.
        var body = """
        {
            "osm": { "name": "Server OSM", "tilemapUrl": "https://elsewhere/{z}/{x}/{y}" },
            "x": { "identifier": "openseamap", "name": "Server seamarks", "tilemapUrl": "https://elsewhere2/{z}/{x}/{y}" },
            "noaa": { "name": "NOAA", "tilemapUrl": "https://noaa/{z}/{x}/{y}" }
        }
        """;
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => body));

        var charts = await api.GetAllAsync();

        await Assert.That(charts.Select(c => c.Identifier)).IsEquivalentTo(
            [BuiltInCharts.OsmIdentifier, BuiltInCharts.OpenSeaMapIdentifier, BuiltInCharts.OsmVectorIdentifier, "noaa"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(charts[0].GetTileUrl()).Contains("tile.openstreetmap.org");
    }

    [Test]
    public async Task GetAllAsync_Reads_A_Zoom_Sent_As_Text()
    {
        var body = """{ "noaa": { "tilemapUrl": "https://noaa/{z}/{x}/{y}", "minzoom": "3", "maxzoom": 18 } }""";
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => body));

        var noaa = (await api.GetAllAsync()).Single(c => c.Identifier == "noaa");

        await Assert.That(noaa.MinZoom).IsEqualTo(3);
        await Assert.That(noaa.MaxZoom).IsEqualTo(18);
    }

    [Test]
    public async Task GetAllAsync_Lists_Vector_Chart_With_Its_RenderKind()
    {
        // @signalk/charts-plugin lists an .mbtiles vector chart as type
        // "tilelayer", format "pbf". It stays in the list (the Layers panel
        // shows it greyed with a badge); ChartLayerController refuses to
        // enable it.
        var body = """
        {
            "harbour-vector": {
                "identifier": "harbour-vector",
                "name": "Harbour vector",
                "type": "tilelayer",
                "format": "pbf",
                "tilemapUrl": "/signalk/chart-tiles/harbour-vector/{z}/{x}/{y}"
            },
            "noaa": {
                "name": "NOAA RNC",
                "type": "tilelayer",
                "format": "png",
                "tilemapUrl": "/signalk/chart-tiles/noaa/{z}/{x}/{y}"
            }
        }
        """;
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => body));

        var skCharts = SkOnly(await api.GetAllAsync());

        await Assert.That(skCharts.Count).IsEqualTo(2);
        var vector = skCharts.First(c => c.Identifier == "harbour-vector");
        await Assert.That(vector.Format).IsEqualTo("pbf");
        await Assert.That(vector.RenderKind).IsEqualTo(ChartRenderKind.VectorPbf);
        await Assert.That(vector.IsRenderable).IsFalse();
        await Assert.That(skCharts.First(c => c.Identifier == "noaa").IsRenderable).IsTrue();
    }

    [Test]
    public async Task GetAllAsync_Falls_Back_To_Dict_Key_For_Missing_Identifier()
    {
        // A lot of signalk-charts-provider installs omit the inner
        // "identifier" field. The dict key is the canonical id then.
        var body = """{ "my-chart": { "name": "X", "tilemapUrl": "https://x/{z}/{x}/{y}" } }""";
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => body));

        var skCharts = SkOnly(await api.GetAllAsync());

        await Assert.That(skCharts.Count).IsEqualTo(1);
        await Assert.That(skCharts[0].Identifier).IsEqualTo("my-chart");
    }

    [Test]
    // The server's own, by its origin and not by the webapp's mount path.
    [Arguments("/signalk/chart-tiles/noaa/{z}/{x}/{y}", ApiTestHelpers.TestBase + "/signalk/chart-tiles/noaa/{z}/{x}/{y}")]
    [Arguments("charts/noaa/{z}/{x}/{y}.png", ApiTestHelpers.TestBase + "/charts/noaa/{z}/{x}/{y}.png")]
    // Another server's.
    [Arguments("https://tile.openstreetmap.org/{z}/{x}/{y}.png", "https://tile.openstreetmap.org/{z}/{x}/{y}.png")]
    [Arguments("HTTP://tiles.local/{z}/{x}/{y}.png", "HTTP://tiles.local/{z}/{x}/{y}.png")]
    public async Task GetAllAsync_Hands_Out_Absolute_Tile_Urls(string sent, string expected)
    {
        var body = $$"""{ "v1": { "tilemapUrl": "{{sent}}" }, "v2": { "url": "{{sent}}" } }""";
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => body));

        var skCharts = SkOnly(await api.GetAllAsync());

        await Assert.That(skCharts.Select(c => c.GetTileUrl()!)).IsEquivalentTo([expected, expected]);
    }

    [Test]
    [Arguments("null")]
    [Arguments("7")]
    [Arguments("""{ "tilemapUrl": "https://bad/{z}/{x}/{y}", "minzoom": 3.5 }""")]
    public async Task GetAllAsync_Leaves_Out_Only_The_Chart_It_Cannot_Read(string malformed)
    {
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ =>
            $$"""{ "bad": {{malformed}}, "good": { "tilemapUrl": "https://good/{z}/{x}/{y}" } }"""));

        var charts = await api.GetAllAsync();

        await Assert.That(charts.Select(c => c.Identifier))
            .IsEquivalentTo([.. api.BuiltIns.Select(c => c.Identifier), "good"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("""[8.5, 47, 9, "48"]""", true)]
    [Arguments("[null, null, null, null]", false)] // the charts plugin, from a bad metadata.json
    [Arguments("[8.5, 47, 9]", false)]
    [Arguments("[8.5, 47, 9, 48, 0]", false)]
    [Arguments("[8.5, 47, 9, 1e999]", false)]
    [Arguments("""[8.5, 47, 9, "north"]""", false)]
    [Arguments("[8.5, 47, 9, [48]]", false)]
    [Arguments("\"8.5,47,9,48\"", false)]
    [Arguments("""{ "west": [8.5] }""", false)]
    [Arguments("null", false)]
    public async Task GetAllAsync_Lists_A_Chart_Without_Its_Malformed_Bounds(string bounds, bool readable)
    {
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ =>
            $$"""{ "c": { "bounds": {{bounds}}, "tilemapUrl": "https://c/{z}/{x}/{y}", "name": "C" } }"""));

        var chart = SkOnly(await api.GetAllAsync()).Single();

        await Assert.That(chart.Name).IsEqualTo("C");
        if (readable) await Assert.That(chart.Bounds!).IsEquivalentTo([8.5, 47, 9, 48], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        else await Assert.That(chart.Bounds).IsNull();
    }

    [Test]
    [Arguments("null")]
    [Arguments("\"\"")]
    [Arguments("7")]
    public async Task GetAllAsync_Gives_A_Chart_Whose_Name_Is_No_Text_That_Of_Its_Id(string name)
    {
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ =>
            $$"""{ "c": { "name": {{name}}, "tilemapUrl": "https://c/{z}/{x}/{y}" } }"""));

        await Assert.That(SkOnly(await api.GetAllAsync()).Single().Name).IsEqualTo("c");
    }

    [Test]
    public async Task GetAllAsync_Lists_An_Id_Once()
    {
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => """
            {
                "a": { "identifier": "noaa", "name": "First", "tilemapUrl": "https://a/{z}/{x}/{y}" },
                "b": { "identifier": "noaa", "name": "Second", "tilemapUrl": "https://b/{z}/{x}/{y}" }
            }
            """));

        await Assert.That(SkOnly(await api.GetAllAsync()).Select(c => c.Name)).IsEquivalentTo(["First"]);
    }

    [Test]
    public async Task GetAllAsync_Drops_Charts_Without_A_TileUrl()
    {
        // A chart entry with no tilemapUrl / url is unusable - filter so
        // the Layers panel doesn't show an entry whose toggle does nothing.
        var body = """
        {
            "broken":   { "name":"No URL"   },
            "empty":    { "name":"Empty URL","tilemapUrl":"" },
            "working":  { "name":"X","tilemapUrl":"https://x/{z}/{x}/{y}" }
        }
        """;
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => body));

        var skCharts = SkOnly(await api.GetAllAsync());

        await Assert.That(skCharts.Count).IsEqualTo(1);
        await Assert.That(skCharts[0].Identifier).IsEqualTo("working");
    }

    [Test]
    public async Task GetAllAsync_Empty_SkResponse_StillReturnsBuiltIns()
    {
        // Empty SK chart list (no plugins, fresh install) still gives
        // the helm a usable Layers panel via the built-in basemaps.
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => "{}"));

        var charts = await api.GetAllAsync();
        var skCharts = SkOnly(charts);

        await Assert.That(skCharts).IsEmpty();
        await Assert.That(charts.Count).IsEqualTo(api.BuiltIns.Count);
    }

    [Test]
    public async Task GetAllAsync_Http_Error_FallsBackToBuiltInsOnly()
    {
        // SK server unreachable / 5xx: ChartApi swallows the error and
        // returns the built-ins rather than surfacing it, because the
        // helm needs a basemap MORE on a degraded server, not less.
        // The failure goes to the dev-console (Console.Error) so the
        // helm's experience is "Layers panel has basemaps + nothing
        // SK-derived" rather than "completely empty Layers panel".
        var http = ApiTestHelpers.MockClient(_ =>
            new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var api = ApiTestHelpers.ChartApi(http);

        var charts = await api.GetAllAsync();

        await Assert.That(charts.Count).IsEqualTo(api.BuiltIns.Count);
        await Assert.That(SkOnly(charts)).IsEmpty();
    }

    [Test]
    public async Task GetAllAsync_TransportTimeoutOrMalformed_FallsBackToBuiltIns()
    {
        // The helm must keep the built-in basemaps whatever the SK
        // server does; a timeout or a garbage body must not escape.
        foreach (var http in ApiTestHelpers.FailingClients())
        {
            var api = ApiTestHelpers.ChartApi(http);
            var charts = await api.GetAllAsync();
            await Assert.That(charts.Count).IsEqualTo(api.BuiltIns.Count);
        }
    }

    [Test]
    public async Task GetAllAsync_Prefers_V1_TilemapUrl_Over_V2_Url_When_Both_Set()
    {
        // SignalkChart.GetTileUrl returns TilemapUrl ?? Url; pin it.
        var body = """
        { "mix": {
            "tilemapUrl":"https://a/{z}/{x}/{y}",
            "url":"https://b/{z}/{x}/{y}"
        } }
        """;
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => body));

        var skCharts = SkOnly(await api.GetAllAsync());
        await Assert.That(skCharts[0].GetTileUrl()).IsEqualTo("https://a/{z}/{x}/{y}");
    }

    private const string V2 = "GET /signalk/v2/api/resources/charts", V1 = "GET /signalk/v1/api/resources/charts";

    /// <summary>The API over a server that answers by method and path, and lists in
    /// <paramref name="asked"/> what it was asked.</summary>
    private static ChartApi Recorded(List<string> asked, Func<string, (HttpStatusCode Status, string Body)> answer) =>
        ApiTestHelpers.ChartApi(ApiTestHelpers.MockClient(request =>
        {
            asked.Add($"{request.Method} {request.RequestUri!.PathAndQuery}{(request.Content is null ? "" : " with a body")}");
            var (status, body) = answer(asked[^1]);
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }));

    private const string OldList = """{ "old": { "tilemapUrl": "/signalk/chart-tiles/old/{z}/{x}/{y}" } }""";

    [Test]
    public async Task GetAllAsync_Lists_The_Charts_Of_Every_Plugin_From_V2()
    {
        // As @signalk/charts-plugin and signalk-charts-provider-simple send them;
        // those after "enc" are in v2 only.
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(request =>
            request.RequestUri!.AbsolutePath == SignalKUrls.ChartsPath ? """
            {
                "noaa": { "type": "tilelayer", "format": "png", "url": "/signalk/chart-tiles/noaa/{z}/{x}/{y}", "layers": [] },
                "enc": { "type": "S-57", "format": "pbf", "url": "/signalk/v1/api/resources/charts/enc/{z}/{x}/{y}", "layers": ["DEPARE"] },
                "kept": { "type": "tilelayer", "format": "png", "url": "/signalk/v1/api/resources/charts/kept/{z}/{x}/{y}", "layers": [], "tileSize": 512 },
                "online": { "type": "tilelayer", "format": "png", "url": "https://tiles.example/{z}/{y}/{x}", "layers": [] },
                "radar": { "type": "WMS", "format": "png", "url": "https://radar.example/ows", "layers": ["rain"] },
                "style": { "type": "mapstyleJSON", "format": "pbf", "url": "https://maps.example/style.json", "layers": [] },
                "cells": { "type": "S-101", "format": "iso8211", "url": "/signalk/v1/api/resources/charts/cells/cells", "layers": [] }
            }
            """ : OldList));

        var charts = SkOnly(await api.GetAllAsync());

        await Assert.That(charts.Select(c => (c.Identifier, c.IsRenderable))).IsEquivalentTo(
            [("noaa", true), ("enc", true), ("kept", true), ("online", true), ("radar", false), ("style", false), ("cells", false)],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(charts[1].IsS57).IsTrue();
        await Assert.That(charts[1].GetTileUrl())
            .IsEqualTo(ApiTestHelpers.TestBase + "/signalk/v1/api/resources/charts/enc/{z}/{x}/{y}");
    }

    [Test]
    // Nothing there: an old server or plugin.
    [Arguments(HttpStatusCode.NotFound, "", true)]
    [Arguments(HttpStatusCode.OK, "{}", true)]
    [Arguments(HttpStatusCode.OK, "null", true)]
    // No answer to go by: the v1 list may lack charts the helm has on.
    [Arguments(HttpStatusCode.InternalServerError, "", false)]
    [Arguments(HttpStatusCode.Unauthorized, "", false)]
    [Arguments(HttpStatusCode.OK, "<html>", false)]
    public async Task GetAllAsync_Asks_V1_Only_When_V2_Has_No_Charts(HttpStatusCode status, string body, bool asksV1)
    {
        var asked = new List<string>();
        var api = Recorded(asked, request => request == V2 ? (status, body) : (HttpStatusCode.OK, OldList));

        await Assert.That(SkOnly(await api.GetAllAsync()).Any(c => c.Identifier == "old")).IsEqualTo(asksV1);
        await Assert.That(asked).IsEquivalentTo(asksV1 ? [V2, V1] : new[] { V2 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    // The v1 answer counts only where v1 is asked.
    [Arguments(HttpStatusCode.OK, "{}", HttpStatusCode.OK, false, true)]
    [Arguments(HttpStatusCode.OK, "{}", HttpStatusCode.NotFound, false, true)]   // no chart plugin
    [Arguments(HttpStatusCode.NotFound, "", HttpStatusCode.NotFound, false, true)]
    [Arguments(HttpStatusCode.OK, "{}", HttpStatusCode.InternalServerError, true, true)]
    [Arguments(HttpStatusCode.InternalServerError, "", HttpStatusCode.OK, true, false)]
    [Arguments(HttpStatusCode.OK, "{ not json", HttpStatusCode.OK, true, false)]
    public async Task GetAllAsync_Tells_A_Server_Without_Charts_From_One_That_Did_Not_Answer(
        HttpStatusCode v2, string body, HttpStatusCode v1, bool failed, bool asksV1)
    {
        var asked = new List<string>();
        var api = Recorded(asked, request => request == V2 ? (v2, body) : (v1, "{}"));

        await Assert.That((await api.GetAllAsync()).Failed).IsEqualTo(failed);
        await Assert.That(asked).IsEquivalentTo(asksV1 ? [V2, V1] : new[] { V2 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Read_Gives_A_Chart_As_The_List_Has_It()
    {
        const string Chart = """{ "name": "Harbour", "type": "tilelayer", "format": "png", "time": "2026", "url": "/tiles/{z}/{x}/{y}" }""";
        var asked = new List<string>();
        var api = Recorded(asked, _ => (HttpStatusCode.OK, $$"""{ "harbour": {{Chart}} }"""));
        var listed = SkOnly(await api.GetAllAsync()).Single();

        var told = api.Read("harbour", System.Text.Json.JsonElement.Parse(Chart));

        await Assert.That(OnaPlotter.Services.Map.ChartListMerge.SameChart(listed, told!)).IsTrue();
        await Assert.That(api.Read("harbour", System.Text.Json.JsonElement.Parse("""{ "name": "Harbour" }"""))).IsNull();
        await Assert.That(asked).IsEquivalentTo([V2]);   // Read asks for nothing
    }

    [Test]
    public async Task The_Vector_Base_Map_Is_Always_Listed_With_The_Address_Known()
    {
        const string Saved = "https://tiles.example/{z}/{x}/{y}.pbf";
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => "{}"),
            ApiTestHelpers.VectorBase(new FakeSettings { VectorBaseTileUrl = Saved }));

        await Assert.That((await api.GetAllAsync()).Select(c => c.Name))
            .IsEquivalentTo(["OpenStreetMap", "OpenSeaMap", "OpenStreetMap vector"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(api.BuiltIns[^1].GetTileUrl()).IsEqualTo(Saved);
        await Assert.That(ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => "{}")).BuiltIns[^1].GetTileUrl()).IsNull();
    }

    [Test]
    public async Task A_Server_Chart_Cannot_Pass_For_The_Vector_Base_Map()
    {
        // Neither by its id nor by claiming a style.
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => """
            {
                "osm-vector": { "name": "Server vector", "format": "pbf", "tilemapUrl": "https://x/{z}/{x}/{y}" },
                "other": {
                    "name": "Other vector", "format": "pbf", "tilemapUrl": "https://y/{z}/{x}/{y}",
                    "vectorStyleId": "osm-base", "VectorStyleId": "s57", "isRenderable": true
                }
            }
            """));

        var charts = await api.GetAllAsync();

        await Assert.That(charts.Select(c => c.Name)).IsEquivalentTo(
            ["OpenStreetMap", "OpenSeaMap", "OpenStreetMap vector", "Other vector"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(charts[^1].VectorStyleId).IsNull();
        await Assert.That(charts[^1].IsRenderable).IsFalse();
    }

    // Half a surrogate pair is no text: it costs that text, not the chart.
    [Test]
    public async Task GetAllAsync_Lists_A_Chart_Without_Its_Broken_Texts()
    {
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => """
            { "c": { "name": "\ud800", "description": "\ud800", "layers": ["\ud800", "SOUNDG"],
                     "bounds": [8.5, 47, 9, "\ud800"], "tilemapUrl": "https://c/{z}/{x}/{y}" } }
            """));

        var chart = SkOnly(await api.GetAllAsync()).Single();

        await Assert.That((chart.Identifier, chart.Name, chart.Description, chart.Bounds))
            .IsEqualTo(("c", "c", (string?)null, (double[]?)null));
        await Assert.That(chart.Layers!).IsEquivalentTo(["SOUNDG"]);
    }

    [Test]
    public async Task A_Server_That_Answers_Null_Leaves_The_Built_Ins()
    {
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => "null"));

        var charts = await api.GetAllAsync();

        await Assert.That(charts.Select(c => c.Identifier)).IsEquivalentTo(api.BuiltIns.Select(c => c.Identifier));
    }

    [Test]
    public async Task A_Listener_For_The_Built_Ins_Hears_Of_A_Change_Until_It_Leaves()
    {
        var internet = ApiTestHelpers.JsonClient(_ => """{ "tiles": ["https://tiles.example/{z}/{x}/{y}.pbf"] }""");
        var vectorBase = ApiTestHelpers.VectorBase(new FakeSettings(), internet);
        var api = ApiTestHelpers.ChartApi(ApiTestHelpers.JsonClient(_ => "{}"), vectorBase);
        int stayed = 0, left = 0;
        void Stay() => stayed++;
        void Leave() => left++;
        api.BuiltInsChanged += Stay;
        api.BuiltInsChanged += Leave;
        api.BuiltInsChanged -= Leave;

        using var held = vectorBase.Hold();

        await Assert.That((stayed, left)).IsEqualTo((1, 0));
    }
}
