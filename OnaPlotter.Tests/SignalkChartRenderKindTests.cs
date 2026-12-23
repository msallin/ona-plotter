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
    // Format wins over a contradicting URL extension.
    [Arguments("tilelayer", "pbf", Ext + ".png", ChartRenderKind.VectorPbf)]
    [Arguments("tilelayer", "png", Ext + ".pbf", ChartRenderKind.RasterXyz)]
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
    [Arguments(null, null, Ext + ".{ext}", ChartRenderKind.RasterXyz)]
    [Arguments(null, null, null, ChartRenderKind.RasterXyz)]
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
    // Neither type nor format: only the ".json" URL makes it unsupported.
    [Arguments(null, null, Ext + ".json", "Unsupported")]
    public async Task Badge_NamesTheFormat(string? type, string? format, string url, string? expected)
    {
        var chart = new SignalkChart { Type = type, Format = format, Url = url };

        await Assert.That(ChartRenderKindText.Badge(chart)).IsEqualTo(expected);
    }

    // ---- Classified once

    [Test]
    public async Task Reads_After_The_First_Allocate_Nothing()
    {
        // The Layers panel and the quick bar read RenderKind / IsOverlay on
        // every render: the first read classifies, the rest read the store.
        var chart = new SignalkChart
        {
            Identifier = "signalk-charts:depth_overlay", Type = " TileLayer ", Format = " image/PNG ",
            Url = "https://t.example/{z}/{x}/{y}.png?key=a",
        };
        _ = chart.RenderKind;

        bool all = true;
        long allocated = Allocations.MinOf(() =>
        {
            for (int i = 0; i < 1000; i++)
                all &= chart.RenderKind == ChartRenderKind.RasterXyz && chart.IsOverlay && chart.IsRenderable;
        });

        await Assert.That(all).IsTrue();
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task Classifying_Allocates_Nothing()
    {
        // Each loop marks the chart for a fresh classification (an input
        // set to the same string) and reads it, so every read classifies.
        const string url = "https://t.example/{z}/{x}/{y}@2x.MVT?key=a.b#frag";
        var chart = new SignalkChart { Identifier = "noaa-enc_13", Type = "tilelayer", Url = url };
        _ = chart.RenderKind;

        long allocated = Allocations.MinOf(() =>
        {
            for (int i = 0; i < 100; i++)
            {
                chart.Url = url;
                _ = chart.IsOverlay;
            }
        });

        await Assert.That(chart.RenderKind).IsEqualTo(ChartRenderKind.VectorPbf);
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task Reads_Classify_Once_Per_Descriptor()
    {
        var chart = new SignalkChart { Identifier = "c", Type = "tilelayer", Url = Plain };
        await Assert.That(chart.ClassificationCount).IsEqualTo(0);

        _ = chart.RenderKind;
        _ = chart.IsOverlay;
        _ = chart.IsRenderable;
        _ = chart.RenderKind;

        await Assert.That(chart.ClassificationCount).IsEqualTo(1);
    }

    [Test]
    [Arguments("identifier")]
    [Arguments("type")]
    [Arguments("format")]
    [Arguments("tilemapUrl")]
    [Arguments("url")]
    public async Task Each_Input_Setter_Reclassifies_On_The_Next_Read_Only(string input)
    {
        var chart = new SignalkChart { Identifier = "c", Url = Plain };
        _ = chart.RenderKind;

        switch (input)
        {
            case "identifier": chart.Identifier = "d"; break;
            case "type": chart.Type = "tilelayer"; break;
            case "format": chart.Format = "png"; break;
            case "tilemapUrl": chart.TilemapUrl = Plain; break;
            case "url": chart.Url = Ext + ".png"; break;
        }
        await Assert.That(chart.ClassificationCount).IsEqualTo(1);
        _ = chart.IsOverlay;
        _ = chart.RenderKind;

        await Assert.That(chart.ClassificationCount).IsEqualTo(2);
    }

    [Test]
    public async Task Other_Setters_Do_Not_Reclassify()
    {
        var chart = new SignalkChart { Identifier = "c", Url = Plain };
        _ = chart.RenderKind;

        chart.Name = "Renamed";
        chart.Opacity = 0.5;
        chart.MinZoom = 3;
        _ = chart.RenderKind;

        await Assert.That(chart.ClassificationCount).IsEqualTo(1);
    }

    [Test]
    [Arguments("type")]
    [Arguments("format")]
    [Arguments("tilemapUrl")]
    [Arguments("url")]
    [Arguments("identifier")]
    public async Task Changing_A_Classified_Input_Reclassifies(string input)
    {
        var chart = new SignalkChart { Identifier = "c", Url = Plain };
        await Assert.That(chart.RenderKind).IsEqualTo(ChartRenderKind.RasterXyz);
        await Assert.That(chart.IsOverlay).IsFalse();

        switch (input)
        {
            case "type": chart.Type = "WMS"; break;
            case "format": chart.Format = "pbf"; break;
            case "tilemapUrl": chart.TilemapUrl = Ext + ".json"; break;
            case "url": chart.Url = "https://t.example/seamark/{z}/{x}/{y}.mvt"; break;
            case "identifier": chart.Identifier = "depth-overlay"; break;
        }

        bool changed = chart.RenderKind != ChartRenderKind.RasterXyz || chart.IsOverlay;
        await Assert.That(changed).IsTrue();
    }

    [Test]
    public async Task Built_Ins_Are_Raster_And_OpenSeaMap_An_Overlay()
    {
        await Assert.That(BuiltInCharts.All.All(c => c.IsRenderable)).IsTrue();
        await Assert.That(BuiltInCharts.All.Single(c => c.Identifier == BuiltInCharts.OpenSeaMapIdentifier).IsOverlay)
            .IsTrue();
    }

    [Test]
    public async Task Refusal_OnlyForNonRaster()
    {
        await Assert.That(ChartRenderKindText.Refusal(ChartRenderKind.RasterXyz)).IsNull();
        await Assert.That(ChartRenderKindText.Refusal(ChartRenderKind.VectorPbf))
            .IsEqualTo("vector charts are not supported yet");
        await Assert.That(ChartRenderKindText.Refusal(ChartRenderKind.StyleJson)).IsNotNull();
        await Assert.That(ChartRenderKindText.Refusal(ChartRenderKind.Unsupported)).IsNotNull();
    }
}
