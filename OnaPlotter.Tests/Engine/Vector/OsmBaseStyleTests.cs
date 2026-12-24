using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>
/// <see cref="OsmBaseStyle"/> through <see cref="StyleMatcher"/>: which
/// OpenMapTiles feature is drawn in which colour at which zoom.
/// </summary>
public class OsmBaseStyleTests
{
    // Every class the style draws, by layer, with its colour and the first
    // zoom it shows at; and some it leaves out.
    private static readonly (string Layer, string Class, string? Brunnel, PaletteColor? Color, int From)[] Features =
    [
        ("landcover", "ice", null, PaletteColor.Ice, 0),
        ("landcover", "wood", null, PaletteColor.Wood, 4),
        ("landcover", "grass", null, PaletteColor.Grass, 6),
        ("landcover", "farmland", null, PaletteColor.Grass, 6),
        ("landcover", "sand", null, PaletteColor.Sand, 8),
        ("landcover", "wetland", null, PaletteColor.Wetland, 8),
        ("landcover", "rock", null, null, 0),
        ("landuse", "residential", null, PaletteColor.BuiltUp, 8),
        ("landuse", "commercial", null, PaletteColor.BuiltUp, 8),
        ("landuse", "industrial", null, PaletteColor.BuiltUp, 8),
        ("landuse", "retail", null, PaletteColor.BuiltUp, 8),
        ("landuse", "cemetery", null, null, 0),
        ("water", "ocean", null, PaletteColor.Water, 0),
        ("water", "lake", "bridge", PaletteColor.Water, 0),
        ("water", "river", "tunnel", null, 0),
        ("waterway", "river", null, PaletteColor.Water, 8),
        ("waterway", "canal", null, PaletteColor.Water, 8),
        ("waterway", "ditch", null, null, 0),
        ("transportation", "motorway", null, PaletteColor.RoadMajor, 5),
        ("transportation", "trunk", "tunnel", PaletteColor.RoadMajor, 5),
        ("transportation", "primary", null, PaletteColor.RoadMajor, 8),
        ("transportation", "secondary", null, PaletteColor.RoadMajor, 8),
        ("transportation", "tertiary", null, PaletteColor.RoadMajor, 8),
        ("transportation", "minor", null, PaletteColor.RoadMinor, 12),
        ("transportation", "service", null, PaletteColor.RoadMinor, 12),
        ("transportation", "track", null, PaletteColor.RoadMinor, 12),
        ("transportation", "path", null, PaletteColor.Path, 12),
        ("transportation", "minor", "tunnel", null, 0),
        ("transportation", "path", "tunnel", null, 0),
        ("transportation", "rail", null, null, 0),
        ("place", "wood", null, null, 0),
    ];

    private static byte[] Tile()
    {
        var writer = new MvtWriter();
        foreach (var layer in Features.GroupBy(f => f.Layer))
        {
            writer.Layer(layer.Key, l =>
            {
                foreach (var feature in layer)
                {
                    List<(string, object)> tags = [("rank", 3L), ("class", feature.Class)];
                    if (feature.Brunnel is { } brunnel) tags.Add(("brunnel", brunnel));
                    l.Line([[0, 0, 9, 9]], [.. tags]);
                }
            });
        }
        return writer.ToArray();
    }

    [Test]
    [Arguments(0)]
    [Arguments(5)]
    [Arguments(8)]
    [Arguments(12)]
    [Arguments(14)]
    [Arguments(15)]
    public async Task Each_Feature_Is_Drawn_By_Its_Rule_From_The_Rules_First_Zoom(int zoom)
    {
        byte[] tile = Tile();
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        var matcher = new StyleMatcher(OsmBaseStyle.Style);
        var buffer = new MvtFeatureBuffer();
        var drawn = new HashSet<int>();
        foreach (var group in Features.GroupBy(f => f.Layer))
        {
            int layer = index.FindLayer(tile, group.Key);
            bool any = matcher.BindLayer(tile, index, layer, zoom);
            int at = 0;
            foreach (var feature in group)
            {
                MvtGeometry.Decode(tile, index, layer, at++, buffer);
                int match = matcher.Match(tile, index, buffer);
                PaletteColor? expected = zoom is <= 14 && zoom >= feature.From ? feature.Color : null;
                PaletteColor? color = match < 0 ? null : OsmBaseStyle.Style.Rules[match].Color;
                await Assert.That(color).IsEqualTo(expected).Because($"{feature} at {zoom}");
                if (match < 0) continue;
                drawn.Add(match);
                await Assert.That(any).IsTrue();
                await Assert.That(OsmBaseStyle.Style.Rules[match].Layer).IsEqualTo(group.Key);
            }
        }
        // At the last zoom every rule but the background has a feature here.
        if (zoom == 14) await Assert.That(drawn.Count).IsEqualTo(OsmBaseStyle.Style.Rules.Length - 1);
    }

    [Test]
    public async Task A_Layer_No_Rule_Can_Match_Is_Not_Bound()
    {
        byte[] tile = new MvtWriter()
            .Layer("landcover", l => l.Polygon([[0, 0, 9, 0, 9, 9]], ("subclass", "wood")))
            .Layer("poi", l => l.Points([1, 1], ("class", "wood")))
            // Rules for the water layer take features without any tag.
            .Layer("water", l => l.Polygon([[0, 0, 9, 0, 9, 9]]))
            .ToArray();
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        var matcher = new StyleMatcher(OsmBaseStyle.Style);
        var buffer = new MvtFeatureBuffer();
        MvtGeometry.Decode(tile, index, 2, 0, buffer);

        await Assert.That(matcher.BindLayer(tile, index, 0, 14)).IsFalse();
        await Assert.That(matcher.BindLayer(tile, index, 1, 14)).IsFalse();
        await Assert.That(matcher.BindLayer(tile, index, 2, 14)).IsTrue();
        await Assert.That(OsmBaseStyle.Style.Rules[matcher.Match(tile, index, buffer)].Layer).IsEqualTo("water");
    }

    [Test]
    public async Task Every_Rule_Has_Widths_Inside_Its_Zooms_If_It_Draws_Lines()
    {
        foreach (var rule in OsmBaseStyle.Style.Rules.ToArray())
        {
            await Assert.That(rule.MinZoom <= rule.MaxZoom).IsTrue();
            if (rule.Part == StylePart.Fill) continue;
            var width = rule.Width;
            await Assert.That(width.Zoom0 >= rule.MinZoom && width.Zoom0 < width.Zoom1 && width.Zoom1 <= rule.MaxZoom).IsTrue().Because($"{rule}");
            await Assert.That(width.Width0 > 0 && width.Width1 >= width.Width0).IsTrue().Because($"{rule}");
        }
    }

    [Test]
    public async Task Fills_Lie_Over_Each_Other_As_The_Land_Does_And_Roads_Cross_Water()
    {
        var style = OsmBaseStyle.Style;
        var fills = style.FillWriteOrder.ToArray().Select(i => style.Rules[i].Color);
        await Assert.That(string.Join(" ", fills)).IsEqualTo("Water BuiltUp Wetland Sand Grass Wood Ice Land");
        await Assert.That(style.Rules[style.FillWriteOrder[^1]].Layer).IsEqualTo("");
        var lines = style.LineWriteOrder.ToArray().Select(i => style.Rules[i].Color);
        await Assert.That(string.Join(" ", lines)).IsEqualTo("RoadMajor RoadMajor RoadMinor Path Water Water");
    }

    [Test]
    public async Task Both_Palettes_Are_Opaque()
    {
        foreach (var palette in new[] { OsmBaseStyle.LightPalette, OsmBaseStyle.DarkPalette })
        {
            await Assert.That(Enum.GetValues<PaletteColor>().All(c => palette[c].A == 255)).IsTrue();
        }
    }
}
