using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>
/// <see cref="OsmBaseStyle"/> through <see cref="StyleMatcher"/>: which
/// OpenMapTiles feature is drawn in which colour at which zoom.
/// </summary>
public class OsmBaseStyleTests
{
    private const MvtGeometryType Area = MvtGeometryType.Polygon, Way = MvtGeometryType.LineString;

    // Every class the style draws, by layer, with its colour and the first
    // zoom it shows at; and some it leaves out.
    private static readonly (string Layer, string Class, MvtGeometryType Type, string? Brunnel, PaletteColor? Color, int From)[] Features =
    [
        ("landcover", "ice", Area, null, PaletteColor.Ice, 0),
        ("landcover", "wood", Area, null, null, 0),
        ("landcover", "grass", Area, null, null, 0),
        ("landcover", "farmland", Area, null, null, 0),
        ("landcover", "sand", Area, null, PaletteColor.Sand, 8),
        ("landcover", "wetland", Area, null, PaletteColor.Wetland, 7),
        ("landcover", "rock", Area, null, PaletteColor.Sand, 11),
        ("landuse", "residential", Area, null, PaletteColor.BuiltUp, 9),
        ("landuse", "commercial", Area, null, PaletteColor.BuiltUp, 9),
        ("landuse", "industrial", Area, null, PaletteColor.BuiltUp, 9),
        ("landuse", "retail", Area, null, PaletteColor.BuiltUp, 9),
        ("landuse", "cemetery", Area, null, null, 0),
        ("water", "ocean", Area, null, PaletteColor.Water, 0),
        ("water", "lake", Area, "bridge", PaletteColor.Water, 0),
        ("water", "dock", Area, null, PaletteColor.Water, 0),
        ("water", "river", Area, "tunnel", null, 0),
        ("water", "swimming_pool", Area, null, null, 0),
        ("waterway", "river", Way, null, PaletteColor.Water, 9),
        ("waterway", "canal", Way, null, PaletteColor.Water, 9),
        ("waterway", "ditch", Way, null, null, 0),
        ("transportation", "motorway", Way, null, PaletteColor.RoadMajor, 5),
        ("transportation", "trunk", Way, "bridge", PaletteColor.RoadMajor, 5),
        ("transportation", "trunk", Way, "tunnel", null, 0),
        ("transportation", "primary", Way, null, PaletteColor.RoadMajor, 8),
        ("transportation", "secondary", Way, null, PaletteColor.RoadMajor, 10),
        ("transportation", "tertiary", Way, null, PaletteColor.RoadMajor, 10),
        ("transportation", "minor", Way, null, PaletteColor.RoadMinor, 13),
        ("transportation", "service", Way, null, PaletteColor.RoadMinor, 13),
        ("transportation", "minor", Way, "tunnel", null, 0),
        ("transportation", "track", Way, null, null, 0),
        ("transportation", "path", Way, null, null, 0),
        ("transportation", "path", Area, null, null, 0),
        ("transportation", "rail", Way, null, null, 0),
        ("transportation", "pier", Area, null, PaletteColor.Land, 12),
        ("transportation", "pier", Way, null, PaletteColor.Coast, 12),
        ("transportation", "ferry", Way, null, PaletteColor.Ferry, 8),
        ("aeroway", "runway", Way, null, PaletteColor.RoadMajor, 10),
        ("park", "national_park", Area, null, PaletteColor.Reserve, 10),
        ("place", "wood", Area, null, null, 0),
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
                    if (feature.Type == Area) l.Polygon([[0, 0, 9, 0, 9, 9]], [.. tags]);
                    else l.Line([[0, 0, 9, 9]], [.. tags]);
                }
            });
        }
        return writer.ToArray();
    }

    [Test]
    [Arguments(0)]
    [Arguments(5)]
    [Arguments(7)]
    [Arguments(8)]
    [Arguments(9)]
    [Arguments(10)]
    [Arguments(11)]
    [Arguments(12)]
    [Arguments(13)]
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
                MvtDecoding.Decode(tile, index, layer, at++, buffer);
                int match = matcher.Match(buffer);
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
            .Layer("landcover", l => l.Polygon([[0, 0, 9, 0, 9, 9]], ("subclass", "sand")))
            .Layer("poi", l => l.Points([1, 1], ("class", "sand")))
            // Rules for the water layer take features without any tag.
            .Layer("water", l => l.Polygon([[0, 0, 9, 0, 9, 9]]))
            .ToArray();
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        var matcher = new StyleMatcher(OsmBaseStyle.Style);
        var buffer = new MvtFeatureBuffer();
        MvtDecoding.Decode(tile, index, 2, 0, buffer);

        await Assert.That(matcher.BindLayer(tile, index, 0, 14)).IsFalse();
        await Assert.That(matcher.BindLayer(tile, index, 1, 14)).IsFalse();
        await Assert.That(matcher.BindLayer(tile, index, 2, 14)).IsTrue();
        await Assert.That(OsmBaseStyle.Style.Rules[matcher.Match(buffer)].Layer).IsEqualTo("water");
    }

    [Test]
    public async Task Every_Rule_Has_Widths_Inside_Its_Zooms_If_It_Draws_Lines()
    {
        foreach (var rule in OsmBaseStyle.Style.Rules.ToArray())
        {
            await Assert.That(rule.MinZoom <= rule.MaxZoom).IsTrue();
            if (!rule.DrawsLines) continue;
            var width = rule.Outline?.Width ?? rule.Width;
            await Assert.That(width.Zoom0 >= rule.MinZoom && width.Zoom0 < width.Zoom1 && width.Zoom1 <= rule.MaxZoom).IsTrue().Because($"{rule}");
            await Assert.That(width.Width0 > 0 && width.Width1 >= width.Width0).IsTrue().Because($"{rule}");
        }
    }

    [Test]
    public async Task Piers_Lie_Over_Water_And_What_Dries_Over_The_Sea_But_Under_Lakes_And_Roads_Cross_All()
    {
        var style = OsmBaseStyle.Style;
        var fills = style.FillWriteOrder.ToArray().Select(i => style.Rules[i].Color);
        await Assert.That(string.Join(" ", fills)).IsEqualTo("Land Water Sand Sand Wetland Water BuiltUp Ice Land");
        await Assert.That(style.Rules[style.FillWriteOrder[^1]].Layer).IsEqualTo("");
        var lines = style.LineWriteOrder.ToArray().Select(i => style.Rules[i].Color);
        await Assert.That(string.Join(" ", lines)).IsEqualTo("Reserve Coast RoadMajor RoadMajor RoadMajor RoadMajor RoadMinor Ferry Land Water Water Water");
    }

    [Test]
    public async Task The_Palettes_Are_Opaque()
    {
        foreach (var palette in new[] { OsmBaseStyle.LightPalette, OsmBaseStyle.DarkPalette, OsmBaseStyle.NightPalette })
        {
            await Assert.That(Enum.GetValues<PaletteColor>().All(c => palette[c].A == 255)).IsTrue();
        }
    }

    // How bright a colour is, 0 to 1, as WCAG has it.
    private static double Luminance(Rgba c)
    {
        static double Linear(byte v) => v / 255.0 is var s && s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }

    private static double Contrast(Rgba a, Rgba b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    [Test]
    public async Task The_Shore_Is_The_Clearest_Line_On_Land_And_On_Water()
    {
        foreach (var p in new[] { OsmBaseStyle.LightPalette, OsmBaseStyle.DarkPalette })
        {
            foreach (var under in new[] { p.Land, p.Water })
            {
                double shore = Contrast(p.Coast, under);
                await Assert.That(shore).IsGreaterThanOrEqualTo(3);
                await Assert.That(new[] { p.RoadMajor, p.RoadMinor, p.Ferry }.All(line => Contrast(line, under) < shore)).IsTrue();
            }
        }
        // By night the filter leaves brightness only: water darkest, shore
        // brightest.
        var night = OsmBaseStyle.NightPalette;
        var others = Enum.GetValues<PaletteColor>().Where(c => c is not (PaletteColor.Water or PaletteColor.Coast)).Select(c => Luminance(night[c])).ToList();
        await Assert.That(Luminance(night.Water)).IsLessThan(others.Min());
        await Assert.That(Luminance(night.Coast)).IsGreaterThan(others.Max());
        // Ground that dries is told from both.
        await Assert.That(Luminance(night.Wetland) / Luminance(night.Water)).IsGreaterThan(5);
        await Assert.That(Luminance(night.Land) / Luminance(night.Wetland)).IsGreaterThan(1.5);
    }
}
