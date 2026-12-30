using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using static OnaPlotter.Engine.Render.Rgba;

namespace OnaPlotter.Engine.Vector;

/// <summary>The colours of <see cref="OsmBaseStyle"/>, at their places in its
/// palettes.</summary>
// A new colour also needs its value in every palette there.
public enum OsmColor : byte
{
    Land, Water, Coast, Ice, Sand, Wetland, BuiltUp, RoadMajor, RoadMinor, Ferry, Reserve,
}

/// <summary>
/// The reference map drawn under the nautical charts from OpenStreetMap data
/// in the OpenMapTiles schema, in the manner of a nautical chart: plain land
/// with a dark coast line, piers, runways, and few, faint roads. The water is
/// one greyed colour, for the map knows no depths: neither the white nor the
/// clear blues that charts give deep and shallow water. No borders, no woods
/// or fields. National parks and nature reserves have a dashed outline, and the
/// names are <see cref="OsmBaseNames"/>.
/// <para>Tidal flats, banks and rocks that dry, reserves and runways are drawn
/// where OpenStreetMap has them, which is not everywhere: where none are drawn,
/// that means nothing.</para>
/// </summary>
public static class OsmBaseStyle
{
    public const string Id = "osm-base";

    /// <summary>The last zoom the tiles have; deeper views stretch
    /// these.</summary>
    internal const byte MaxZoom = 14;

    /// <summary>The classes of the tiles' <c>park</c> layer that are no reserve
    /// on the water: hunting grounds, forests, monuments, a beach of a state.
    /// Every other one is outlined and named, for the class is as often a free
    /// text of the mapper's ("National Wildlife Refuge", "Vogelschutzgebiet")
    /// as one of a few words, and a reserve left out is one a boat may anchor
    /// in.</summary>
    internal static readonly string[] NotReserveClasses =
        ["historic", "historic_site", "game_land", "forest_reserve", "MCF", "State Beach"];

    private static readonly StyleTag Tunnel = new("brunnel", "tunnel");

    private static readonly WidthStops Shore = new(6, 1, 13, 1.5f);

    // Bottom to top. A new layer or class is one more line here; the test
    // tile of OsmBaseStyleTests wants a feature for it.
    public static VectorStyle Style { get; } = new(Id,
    [
        Area("", new("", []), 0, OsmColor.Land),
        Cover("landcover", 0, OsmColor.Ice, "ice"),
        Cover("landuse", 9, OsmColor.BuiltUp, "residential", "commercial", "industrial", "retail"),
        // The sea's shore is the clearest line of the map; other waters have a
        // thinner one where they are narrow.
        Water(Shoreline(Shore) with { HasCuts = true }, "ocean"),
        // The sea reaches to the high water line, so what dries lies in it: tidal
        // flats in the green of marshes, sandbanks and rocks as pale as beaches.
        // A lake or a river lies over the marsh around it.
        Cover("landcover", 7, OsmColor.Wetland, "wetland"),
        Cover("landcover", 8, OsmColor.Sand, "sand"),
        Cover("landcover", 11, OsmColor.Sand, "rock"),
        Water(Shoreline(Shore) with { FullAtPx = 5 }),
        // In the colour of the water: one runs down the middle of every river
        // and basin that is an area as well.
        Way("waterway", new("class", ["river", "canal"]), 9, OsmColor.Water, new(9, 0.75f, MaxZoom, 1.5f)),
        // The water lies under them too.
        Area("transportation", new("class", ["pier"]), 12, OsmColor.Land, Shoreline(new(12, 1, MaxZoom, 1.25f))),
        Way("transportation", new("class", ["ferry"]), 8, OsmColor.Ferry, new(8, 1, MaxZoom, 1)) with { DashPx = 4, GapPx = 3 },
        Road(13, OsmColor.RoadMinor, new(13, 0.75f, MaxZoom, 1), "minor", "service"),
        Road(10, OsmColor.RoadMajor, new(10, 0.5f, MaxZoom, 1), "secondary", "tertiary"),
        Road(8, OsmColor.RoadMajor, new(8, 0.6f, MaxZoom, 1.25f), "primary"),
        Road(5, OsmColor.RoadMajor, new(5, 0.5f, MaxZoom, 1.5f), "motorway", "trunk"),
        Way("aeroway", new("class", ["runway"]), 10, OsmColor.RoadMajor, new(10, 1.5f, MaxZoom, 5)),
        Way("transportation", new("class", ["pier"]), 12, OsmColor.Coast, new(12, 1, MaxZoom, 1.5f)),
        new("park", new("class", [], [.. NotReserveClasses.Select(c => new StyleTag("class", c))]),
            10, MaxZoom, StylePart.Border, (byte)OsmColor.Reserve, new(10, 0.75f, MaxZoom, 1.5f), DashPx: 6, GapPx: 4),
    ]);

    /// <summary>The colours on the page's light theme.</summary>
    public static StylePalette LightPalette { get; } = Palette(
        Land: FromRgb(0xF5EACB), Water: FromRgb(0xC1D4DE), Coast: FromRgb(0x3F667F), Ice: FromRgb(0xF6F5EE), Sand: FromRgb(0xFAF4E1),
        Wetland: FromRgb(0xBFCBA3), BuiltUp: FromRgb(0xE8DAB0), RoadMajor: FromRgb(0xC9B58A), RoadMinor: FromRgb(0xDDD1AE), Ferry: FromRgb(0x7E9BAE), Reserve: FromRgb(0x5B8C4F));

    /// <summary>The colours on its dark theme.</summary>
    public static StylePalette DarkPalette { get; } = Palette(
        Land: FromRgb(0x4A4636), Water: FromRgb(0x1B2A35), Coast: FromRgb(0x8AA9BA), Ice: FromRgb(0x585A5A), Sand: FromRgb(0x55503F),
        Wetland: FromRgb(0x3D5943), BuiltUp: FromRgb(0x5A5440), RoadMajor: FromRgb(0x7A7260), RoadMinor: FromRgb(0x5F5A49), Ferry: FromRgb(0x5C7B8D), Reserve: FromRgb(0x6E9F62));

    /// <summary>The colours on its high-contrast theme: saturated land, water
    /// well apart from it, and dark lines. The water is greyer than any depth
    /// shade of an electronic chart, as it claims no depth.</summary>
    public static StylePalette HighContrastPalette { get; } = Palette(
        Land: FromRgb(0xFFE08A), Water: FromRgb(0xA6BAC6), Coast: FromRgb(0x000000), Ice: FromRgb(0xF4F4F0), Sand: FromRgb(0xFFF3C4),
        Wetland: FromRgb(0x86AA5C), BuiltUp: FromRgb(0xE9BE5E), RoadMajor: FromRgb(0x8A6420), RoadMinor: FromRgb(0xB08A40), Ferry: FromRgb(0x3E6076), Reserve: FromRgb(0x1F6B1A));

    /// <summary>The colours in night mode, whose filter dims them as it does
    /// a chart of images. It leaves brightness only, white at 1.6 times black
    /// (WCAG contrast), so water, tidal flats, land and shore share that evenly,
    /// from black up, for each to be told from the next.</summary>
    public static StylePalette NightPalette { get; } = Palette(
        Land: FromRgb(0xDCC79A), Water: FromRgb(0x0E1A20), Coast: FromRgb(0xFFFFFF), Ice: FromRgb(0xEAE4D0), Sand: FromRgb(0xE6D4AC),
        Wetland: FromRgb(0x929276), BuiltUp: FromRgb(0xC9B68B), RoadMajor: FromRgb(0xAA966C), RoadMinor: FromRgb(0xC0AC80), Ferry: FromRgb(0x64808F), Reserve: FromRgb(0x6A8260));

    /// <summary>The map as a chart. Its tiles are made to be shown 512 CSS px
    /// wide, and it covers the world: a missing one is no hole to fill.</summary>
    public static VectorChartStyle Chart { get; } = new()
    {
        Rules = Style,
        Light = LightPalette,
        Dark = DarkPalette,
        HighContrast = HighContrastPalette,
        Night = NightPalette,
        ZoomOffset = -1,
        Missing = MissingTile.Nothing,
        MayFade = true,
    };

    // In the order of OsmColor.
    private static StylePalette Palette(Rgba Land, Rgba Water, Rgba Coast, Rgba Ice, Rgba Sand,
        Rgba Wetland, Rgba BuiltUp, Rgba RoadMajor, Rgba RoadMinor, Rgba Ferry, Rgba Reserve) =>
        new([Land, Water, Coast, Ice, Sand, Wetland, BuiltUp, RoadMajor, RoadMinor, Ferry, Reserve]);

    private static StyleRule Area(string layer, StyleMatch match, byte minZoom, OsmColor color, StyleOutline? outline = null) =>
        new(layer, match, minZoom, MaxZoom, StylePart.Fill, (byte)color, Outline: outline);

    private static StyleRule Way(string layer, StyleMatch match, byte minZoom, OsmColor color, WidthStops width) =>
        new(layer, match, minZoom, MaxZoom, StylePart.Line, (byte)color, width);

    private static StyleOutline Shoreline(WidthStops width) => new((byte)OsmColor.Coast, width);

    private static StyleRule Cover(string layer, byte minZoom, OsmColor color, params string[] classes) =>
        Area(layer, new("class", classes), minZoom, color);

    private static StyleRule Water(StyleOutline shore, params string[] classes) =>
        Area("water", new("class", classes, Tunnel, new("class", "swimming_pool")), 0, OsmColor.Water, shore);

    private static StyleRule Road(byte minZoom, OsmColor color, WidthStops width, params string[] classes) =>
        Way("transportation", new("class", classes, Tunnel), minZoom, color, width);
}
