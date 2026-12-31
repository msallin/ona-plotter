using System.Text.Json;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="SignalkChart.RenderKind"/> and the helm-facing text in
/// <see cref="ChartRenderKindText"/>. A raster chart misread as vector would
/// be refused (the helm loses a chart); a vector chart misread as raster
/// would be pushed to the raster tile layer and draw blank without an error.
/// </summary>
public class SignalkChartRenderKindTests
{
    private const string Ext = "https://t.example/c/{z}/{x}/{y}";
    private const string Plain = "/signalk/chart-tiles/noaa/{z}/{x}/{y}";

    [Test]
    // Format decides under a tile-layer type, case-insensitively.
    [Arguments("tilelayer", "png", Plain, ChartRenderKind.RasterXyz)]
    [Arguments("tilelayer", "jpg", Plain, ChartRenderKind.RasterXyz)]
    [Arguments("tilelayer", "JPEG", Plain, ChartRenderKind.RasterXyz)]
    [Arguments("tilelayer", "webp", Plain, ChartRenderKind.RasterXyz)]
    [Arguments("tilelayer", " png ", Plain, ChartRenderKind.RasterXyz)]
    [Arguments("tilelayer", "pbf", Plain, ChartRenderKind.VectorPbf)]
    [Arguments("TileLayer", "PBF", Plain, ChartRenderKind.VectorPbf)]
    [Arguments("tilelayer", "mvt", Plain, ChartRenderKind.VectorPbf)]
    [Arguments("tilelayer", "tiff", Plain, ChartRenderKind.Unsupported)]
    [Arguments("tilelayer", "gif", Plain, ChartRenderKind.RasterXyz)]
    // MBTiles also allows media types in format.
    [Arguments("tilelayer", "image/png", Plain, ChartRenderKind.RasterXyz)]
    [Arguments(null, "Image/JPEG", Plain, ChartRenderKind.RasterXyz)]
    [Arguments(null, "image/webp", Plain, ChartRenderKind.RasterXyz)]
    [Arguments(null, "image/jpg", Plain, ChartRenderKind.RasterXyz)]
    [Arguments(null, "Image/GIF", Plain, ChartRenderKind.RasterXyz)]
    [Arguments(null, "application/x-protobuf", Plain, ChartRenderKind.VectorPbf)]
    [Arguments(null, "application/vnd.mapbox-vector-tile", Plain, ChartRenderKind.VectorPbf)]
    [Arguments(null, "image/tiff", Plain, ChartRenderKind.Unsupported)]
    // The type check is a denylist: an unknown type lets format or URL decide.
    [Arguments("raster", "png", Plain, ChartRenderKind.RasterXyz)]
    [Arguments("xyz", null, Plain, ChartRenderKind.RasterXyz)]
    [Arguments("xyz", null, Ext + ".jpg90", ChartRenderKind.RasterXyz)]
    [Arguments("raster", "tiff", Plain, ChartRenderKind.Unsupported)]
    [Arguments("xyz", null, Ext + ".pbf", ChartRenderKind.VectorPbf)]
    // Either saying vector tiles is enough.
    [Arguments("tilelayer", "pbf", Ext + ".png", ChartRenderKind.VectorPbf)]
    [Arguments("tilelayer", "png", Ext + ".pbf", ChartRenderKind.VectorPbf)]
    // A placeholder that glTiles.js leaves as it is.
    [Arguments("tilelayer", "png", "https://t.example/{time}/{z}/{x}/{y}.png", ChartRenderKind.Unsupported)]
    [Arguments(null, null, Ext + ".png?key={apikey}", ChartRenderKind.Unsupported)]
    [Arguments("tilelayer", "png", "https://t.example/{}/{time}/{z}/{x}/{y}.png", ChartRenderKind.Unsupported)]
    [Arguments("tilelayer", "png", "https://{s}.t.example/{z}/{x}/{-y}{r}.png", ChartRenderKind.RasterXyz)]
    [Arguments("tilelayer", "png", Ext + ".png?a={", ChartRenderKind.RasterXyz)]
    [Arguments("tilelayer", "png", "https://t.example/x{2024}{}/{z}/{x}/{y}?rule={\"a\":1}", ChartRenderKind.RasterXyz)]
    // The MBTiles metadata.json types are tile layers too.
    [Arguments("overlay", "png", Plain, ChartRenderKind.RasterXyz)]
    [Arguments("BaseLayer", "pbf", Plain, ChartRenderKind.VectorPbf)]
    // No type at all is a tile layer.
    [Arguments(null, "png", Plain, ChartRenderKind.RasterXyz)]
    [Arguments("", "mvt", Plain, ChartRenderKind.VectorPbf)]
    // The known non-tile types are refused whatever the format.
    [Arguments("mapstyleJSON", null, Ext + ".json", ChartRenderKind.StyleJson)]
    [Arguments("MAPSTYLEJSON", "pbf", Plain, ChartRenderKind.StyleJson)]
    [Arguments("S-57", null, Plain, ChartRenderKind.Unsupported)]
    [Arguments("WMS", "png", Ext + ".png", ChartRenderKind.Unsupported)]
    [Arguments("WMTS", "png", Plain, ChartRenderKind.Unsupported)]
    [Arguments("tileJSON", null, Ext + ".json", ChartRenderKind.Unsupported)]
    // Without a format the URL extension decides; no extension is raster.
    [Arguments("tilelayer", null, Plain, ChartRenderKind.RasterXyz)]
    [Arguments(null, null, Plain, ChartRenderKind.RasterXyz)]
    [Arguments(null, "", Ext + ".png", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, Ext + ".PNG", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, Ext + "@2x.webp", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, Ext + ".jpeg?token=a.pbf", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, Ext + ".pbf", ChartRenderKind.VectorPbf)]
    [Arguments(null, null, Ext + ".mvt?key=k#frag", ChartRenderKind.VectorPbf)]
    [Arguments(null, null, Ext + ".json", ChartRenderKind.Unsupported)]
    [Arguments(null, null, Ext + ".JSON?v=2", ChartRenderKind.Unsupported)]
    // Any other extension is raster: refusal needs positive evidence.
    [Arguments(null, null, Ext + ".gif", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, Ext + ".jpg90", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, Ext + ".png32", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, Ext + ".png256", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, Ext + ".tiff", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, "https://api.mapbox.com/v4/mapbox.satellite/{z}/{x}/{y}@2x.jpg90?access_token=pk.abc", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, "https://t.example/tile.php?z={z}&x={x}&y={y}", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, "https://t.example/tiles.aspx?z={z}&x={x}&y={y}", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, "https://t.example/handler.ashx?z={z}&x={x}&y={y}", ChartRenderKind.RasterXyz)]
    [Arguments("tilelayer", null, "https://t.example/cgi-bin/tile.cgi?z={z}&x={x}&y={y}", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, "https://t.example/v1.2/{z}/{x}/{y}", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, Ext + ".", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, Ext + ".{ext}", ChartRenderKind.Unsupported)]
    [Arguments(null, null, null, ChartRenderKind.RasterXyz)]
    // Only a dot in the last segment of the path starts an extension.
    [Arguments(null, null, Ext + "/.pbf", ChartRenderKind.VectorPbf)]
    [Arguments(null, null, Plain + "/json", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, "?tiles={z}.{x}.{y}.pbf", ChartRenderKind.RasterXyz)]
    public async Task RenderKind_FromTypeFormatAndUrl(
        string? type, string? format, string? url, ChartRenderKind expected)
    {
        var chart = new SignalkChart { Identifier = "c", Type = type, Format = format, Url = url };

        await Assert.That(chart.RenderKind).IsEqualTo(expected);
        await Assert.That(chart.IsRenderable).IsEqualTo(expected == ChartRenderKind.RasterXyz);
    }

    [Test]
    public async Task RenderKind_PrefersV1TilemapUrlExtension()
    {
        // GetTileUrl prefers tilemapUrl, so its extension is the one drawn.
        var chart = new SignalkChart { TilemapUrl = Ext + ".pbf", Url = Ext + ".png" };

        await Assert.That(chart.RenderKind).IsEqualTo(ChartRenderKind.VectorPbf);
    }

    [Test]
    public async Task BuiltIn_Charts_Are_Raster()
    {
        foreach (var chart in BuiltInCharts.All)
        {
            await Assert.That(chart.RenderKind).IsEqualTo(ChartRenderKind.RasterXyz);
            await Assert.That(chart.IsRenderable).IsTrue();
        }
    }

    [Test]
    public async Task ChartsPlugin_Descriptors_Classified()
    {
        // Real @signalk/charts-plugin shapes: an .mbtiles vector chart and a
        // raster tile directory, both served through the plugin's own
        // extension-less tile path.
        var vector = new SignalkChart
        {
            Identifier = "osm-vector", Type = "tilelayer", Format = "pbf",
            TilemapUrl = "/signalk/chart-tiles/osm-vector/{z}/{x}/{y}",
        };
        var raster = new SignalkChart
        {
            Identifier = "noaa-rnc", Type = "tilelayer", Format = "png",
            TilemapUrl = "/signalk/chart-tiles/noaa-rnc/{z}/{x}/{y}",
        };

        await Assert.That(vector.RenderKind).IsEqualTo(ChartRenderKind.VectorPbf);
        await Assert.That(raster.RenderKind).IsEqualTo(ChartRenderKind.RasterXyz);
    }

    [Test]
    [Arguments("tilelayer", "png", Plain, null)]
    [Arguments("tilelayer", "pbf", Plain, "Vector")]
    [Arguments("mapstyleJSON", null, Plain, "Style")]
    [Arguments("S-57", null, Plain, "S-57")]
    [Arguments(" WMS ", "png", Plain, "WMS")]
    [Arguments("raster", "tiff", Plain, "TIFF")]
    [Arguments("tilelayer", "tiff", Plain, "TIFF")]
    [Arguments("tilelayer", "png", Ext + ".png?key={apikey}", "Unsupported")]
    // Neither type nor format: only the ".json" URL makes it unsupported.
    [Arguments(null, null, Ext + ".json", "Unsupported")]
    public async Task Badge_NamesTheFormat(string? type, string? format, string url, string? expected)
    {
        var chart = new SignalkChart { Type = type, Format = format, Url = url };

        await Assert.That(ChartRenderKindText.Badge(chart, chart.RenderKind)).IsEqualTo(expected);
    }

    // ---- Classified again when the descriptor changes

    [Test]
    public async Task Repeated_Reads_Give_The_Same_Answer()
    {
        var chart = new SignalkChart { Identifier = "c", Type = "overlay", Format = "pbf", Url = Plain };

        for (int read = 0; read < 2; read++)
        {
            await Assert.That(chart.RenderKind).IsEqualTo(ChartRenderKind.VectorPbf);
            await Assert.That(chart.IsOverlay).IsTrue();
            await Assert.That(chart.IsRenderable).IsFalse();
        }
    }

    [Test]
    public async Task The_Name_Does_Not_Make_A_Chart_An_Overlay()
    {
        var chart = new SignalkChart { Identifier = "c", Url = Plain, Name = "Seamark overlay" };

        await Assert.That(chart.RenderKind).IsEqualTo(ChartRenderKind.RasterXyz);
        await Assert.That(chart.IsOverlay).IsFalse();
    }

    [Test]
    [Arguments("type", null, "WMS")]
    [Arguments("format", null, "pbf")]
    [Arguments("tilemapUrl", null, Ext + ".json")]
    [Arguments("url", Plain, "https://t.example/seamark/{z}/{x}/{y}.mvt")]
    [Arguments("identifier", "c", "depth-overlay")]
    public async Task Changing_A_Classified_Input_Reclassifies(string input, string? original, string changedTo)
    {
        var chart = new SignalkChart { Identifier = "c", Url = Plain };
        await Assert.That(chart.RenderKind).IsEqualTo(ChartRenderKind.RasterXyz);
        await Assert.That(chart.IsOverlay).IsFalse();

        Action<string?> set = input switch
        {
            "type" => v => chart.Type = v,
            "format" => v => chart.Format = v,
            "tilemapUrl" => v => chart.TilemapUrl = v,
            "url" => v => chart.Url = v!,
            "identifier" => v => chart.Identifier = v!,
            _ => throw new ArgumentOutOfRangeException(nameof(input)),
        };

        set(changedTo);
        bool changed = chart.RenderKind != ChartRenderKind.RasterXyz || chart.IsOverlay;
        await Assert.That(changed).IsTrue();

        set(original);
        await Assert.That(chart.RenderKind).IsEqualTo(ChartRenderKind.RasterXyz);
        await Assert.That(chart.IsOverlay).IsFalse();
    }

    [Test]
    [Arguments("png", false, null)]
    [Arguments("pbf", false, "only S-57 vector charts are supported")]
    [Arguments("pbf", true, null)]
    // The style is for vector tiles; it makes nothing else drawable.
    [Arguments("tiff", true, "this chart format is not supported")]
    public async Task Only_Raster_Charts_And_Vector_Ones_With_A_Style_Are_Drawn(string format, bool styled, string? refusal)
    {
        var chart = new SignalkChart { Url = Plain, Format = format, VectorStyleId = styled ? OsmBaseStyle.Id : null };

        await Assert.That(ChartRenderKindText.Refusal(chart)).IsEqualTo(refusal);
        await Assert.That(chart.IsRenderable).IsEqualTo(refusal is null);
    }

    // ---- Electronic charts

    // The entry of one chart as each server lists it.
    private const string ProviderSimple = """
        { "identifier": "noaa-enc", "name": "NOAA ENC", "type": "S-57", "format": "pbf", "minzoom": 9, "maxzoom": 16,
          "url": "/plugins/charts-provider-simple/noaa-enc/{z}/{x}/{y}", "layers": ["BOYLAT", "DEPARE", "SOUNDG"] }
        """;
    private const string Plugin310 = """
        { "identifier": "noaa-enc", "type": "S-57", "format": "pbf", "scale": 250000,
          "tilemapUrl": "/signalk/chart-tiles/noaa-enc/{z}/{x}/{y}", "chartLayers": ["ACHARE", "LNDARE"] }
        """;
    private const string Plugin39V1 = """
        { "identifier": "noaa-enc", "type": "tilelayer", "format": "pbf",
          "tilemapUrl": "/signalk/chart-tiles/noaa-enc/{z}/{x}/{y}", "chartLayers": ["ACHARE", "COALNE"] }
        """;
    private const string Plugin39V2 = """
        { "identifier": "noaa-enc", "type": "tilelayer", "format": "pbf",
          "url": "/signalk/chart-tiles/noaa-enc/{z}/{x}/{y}", "layers": ["DEPCNT"] }
        """;

    [Test]
    [Arguments(ProviderSimple)]
    [Arguments(Plugin310)]
    [Arguments(Plugin39V1)]
    [Arguments(Plugin39V2)]
    public async Task An_S57_Chart_Of_Every_Server_Is_Drawn(string json)
    {
        var chart = JsonSerializer.Deserialize<SignalkChart>(json)!;

        await Assert.That(chart.VectorStyleId).IsEqualTo(S57Style.Id);
        await Assert.That(chart.IsRenderable && chart.IsS57 && !chart.IsVectorBase).IsTrue();
        await Assert.That(ChartRenderKindText.Badge(chart, chart.RenderKind)).IsEqualTo("S-57");
        await Assert.That(ChartRenderKindText.NotShown(chart)).Contains("landmarks");
    }

    [Test]
    [Arguments("tilelayer", "pbf", Plain, "water", ChartRenderKind.VectorPbf)]
    [Arguments("tilelayer", "pbf", Plain, null, ChartRenderKind.VectorPbf)]
    [Arguments("tilelayer", "png", Plain, "DEPARE", ChartRenderKind.RasterXyz)]
    [Arguments("WMS", "pbf", Plain, "DEPARE", ChartRenderKind.Unsupported)]
    [Arguments("S-57", null, Plain, "DEPARE", ChartRenderKind.Unsupported)]
    [Arguments("S-57", "png", Plain, null, ChartRenderKind.Unsupported)]
    public async Task What_Is_No_S57_Chart_In_Vector_Tiles_Has_No_Style(string type, string? format, string url, string? layer, ChartRenderKind kind)
    {
        var chart = new SignalkChart { Type = type, Format = format, Url = url, Layers = layer is null ? null : [layer] };

        await Assert.That(chart.VectorStyleId).IsNull();
        await Assert.That(chart.RenderKind).IsEqualTo(kind);
        await Assert.That(ChartRenderKindText.NotShown(chart)).IsNull();
    }

    [Test]
    [Arguments("s-57", "mvt", Plain)]
    [Arguments(" S-57 ", null, Ext + ".pbf")]
    public async Task The_Type_And_Vector_Tiles_Are_Enough(string type, string? format, string url) =>
        await Assert.That(new SignalkChart { Type = type, Format = format, Url = url }.IsS57).IsTrue();

    // A server that lists a chart as tiles like any other still names its layers.
    [Test]
    [Arguments("LNDARE")]
    [Arguments("DEPARE")]
    public async Task Land_Or_Depth_Areas_Alone_Are_Enough(string layer) =>
        await Assert.That(new SignalkChart { Type = "tilelayer", Format = "pbf", Url = Plain, Layers = [layer] }.IsS57).IsTrue();

    [Test]
    public async Task An_S57_Chart_Is_No_Overlay_Whatever_Its_Name()
    {
        var chart = new SignalkChart { Identifier = "seamark-overlay", Type = "tilelayer", Format = "pbf", Url = Plain };
        await Assert.That(chart.IsOverlay).IsTrue();

        chart.Layers = ["SOUNDG"];
        await Assert.That(chart.IsOverlay).IsFalse();
    }

    [Test]
    // A list of anything else must not cost the helm the whole chart list.
    [Arguments("\"DEPARE\"")]
    [Arguments("{\"a\": [1]}")]
    [Arguments("7")]
    [Arguments("null")]
    [Arguments("[]")]
    [Arguments("[1, null, [\"DEPARE\"], {\"id\": \"DEPARE\"}]")]
    public async Task A_List_Of_Layers_That_Is_None_Is_Passed_Over(string layers)
    {
        var chart = JsonSerializer.Deserialize<SignalkChart>($$"""{ "layers": {{layers}}, "format": "pbf", "name": "After it" }""")!;

        await Assert.That(chart.Name).IsEqualTo("After it");
        await Assert.That(chart.IsS57).IsFalse();
    }

    [Test]
    public async Task Layers_And_Bounds_Are_Written_As_They_Were_Read()
    {
        var chart = JsonSerializer.Deserialize<SignalkChart>("""{ "layers": ["DEPARE", 7, "SOUNDG"], "bounds": [8, "47", 9, 48] }""")!;
        using var written = JsonDocument.Parse(JsonSerializer.Serialize(chart));

        await Assert.That(written.RootElement.GetProperty("layers").GetRawText()).IsEqualTo("[\"DEPARE\",\"SOUNDG\"]");
        await Assert.That(written.RootElement.GetProperty("bounds").GetRawText()).IsEqualTo("[8,47,9,48]");
        await Assert.That(written.RootElement.GetProperty("chartLayers").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task A_Chart_That_Says_Nothing_About_Itself_May_Be_Upscaled_And_Is_Not_Trusted()
    {
        var chart = JsonSerializer.Deserialize<SignalkChart>("{}")!;

        await Assert.That((chart.Name, chart.Attribution, chart.AllowUpscale, chart.IsTrustedAttribution))
            .IsEqualTo(("", "", true, false));
    }

    [Test]
    public async Task A_Style_Document_Is_Refused() =>
        await Assert.That(ChartRenderKindText.Refusal(new SignalkChart { Url = Plain, Type = "mapstyleJSON" }))
            .IsEqualTo("style charts are not supported yet");
}
