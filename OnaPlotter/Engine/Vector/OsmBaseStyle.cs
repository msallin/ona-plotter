using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Vector;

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
        new("", new("", []), 0, MaxZoom, StylePart.Fill, PaletteColor.Land),
        Cover("landcover", 0, PaletteColor.Ice, "ice"),
        Cover("landuse", 9, PaletteColor.BuiltUp, "residential", "commercial", "industrial", "retail"),
        // The sea's shore is the clearest line of the map; other waters have a
        // thinner one where they are narrow.
        Water(new(PaletteColor.Coast, Shore, HasCuts: true), "ocean"),
        // The sea reaches to the high water line, so what dries lies in it: tidal
        // flats in the green of marshes, sandbanks and rocks as pale as beaches.
        // A lake or a river lies over the marsh around it.
        Cover("landcover", 7, PaletteColor.Wetland, "wetland"),
        Cover("landcover", 8, PaletteColor.Sand, "sand"),
        Cover("landcover", 11, PaletteColor.Sand, "rock"),
        Water(new(PaletteColor.Coast, Shore, FullAtPx: 5)),
        // In the colour of the water: one runs down the middle of every river
        // and basin that is an area as well.
        new("waterway", new("class", ["river", "canal"]), 9, MaxZoom, StylePart.Line, PaletteColor.Water, new(9, 0.75f, MaxZoom, 1.5f)),
        // The water lies under them too.
        new("transportation", new("class", ["pier"]), 12, MaxZoom, StylePart.Fill, PaletteColor.Land,
            Outline: new(PaletteColor.Coast, new(12, 1, MaxZoom, 1.25f))),
        new("transportation", new("class", ["ferry"]), 8, MaxZoom, StylePart.Line, PaletteColor.Ferry, new(8, 1, MaxZoom, 1), DashPx: 4, GapPx: 3),
        Road(13, PaletteColor.RoadMinor, new(13, 0.75f, MaxZoom, 1), "minor", "service"),
        Road(10, PaletteColor.RoadMajor, new(10, 0.5f, MaxZoom, 1), "secondary", "tertiary"),
        Road(8, PaletteColor.RoadMajor, new(8, 0.6f, MaxZoom, 1.25f), "primary"),
        Road(5, PaletteColor.RoadMajor, new(5, 0.5f, MaxZoom, 1.5f), "motorway", "trunk"),
        new("aeroway", new("class", ["runway"]), 10, MaxZoom, StylePart.Line, PaletteColor.RoadMajor, new(10, 1.5f, MaxZoom, 5)),
        new("transportation", new("class", ["pier"]), 12, MaxZoom, StylePart.Line, PaletteColor.Coast, new(12, 1, MaxZoom, 1.5f)),
        new("park", new("class", [], [.. NotReserveClasses.Select(c => new StyleTag("class", c))]),
            10, MaxZoom, StylePart.Border, PaletteColor.Reserve, new(10, 0.75f, MaxZoom, 1.5f), DashPx: 6, GapPx: 4),
    ]);

    /// <summary>The colours on the page's light theme.</summary>
    public static StylePalette LightPalette { get; } = new(
        Land: Rgb(0xF5EACB), Water: Rgb(0xC1D4DE), Coast: Rgb(0x3F667F), Ice: Rgb(0xF6F5EE), Sand: Rgb(0xFAF4E1),
        Wetland: Rgb(0xBFCBA3), BuiltUp: Rgb(0xE8DAB0), RoadMajor: Rgb(0xC9B58A), RoadMinor: Rgb(0xDDD1AE), Ferry: Rgb(0x7E9BAE), Reserve: Rgb(0x5B8C4F));

    /// <summary>The colours on its dark theme.</summary>
    public static StylePalette DarkPalette { get; } = new(
        Land: Rgb(0x4A4636), Water: Rgb(0x1B2A35), Coast: Rgb(0x8AA9BA), Ice: Rgb(0x585A5A), Sand: Rgb(0x55503F),
        Wetland: Rgb(0x3D5943), BuiltUp: Rgb(0x5A5440), RoadMajor: Rgb(0x7A7260), RoadMinor: Rgb(0x5F5A49), Ferry: Rgb(0x5C7B8D), Reserve: Rgb(0x6E9F62));

    /// <summary>The colours in night mode, whose filter dims them as it does
    /// a chart of images. It leaves brightness only, white at 1.6 times black
    /// (WCAG contrast), so water, tidal flats, land and shore share that evenly,
    /// from black up, for each to be told from the next.</summary>
    public static StylePalette NightPalette { get; } = new(
        Land: Rgb(0xDCC79A), Water: Rgb(0x0E1A20), Coast: Rgb(0xFFFFFF), Ice: Rgb(0xEAE4D0), Sand: Rgb(0xE6D4AC),
        Wetland: Rgb(0x929276), BuiltUp: Rgb(0xC9B68B), RoadMajor: Rgb(0xAA966C), RoadMinor: Rgb(0xC0AC80), Ferry: Rgb(0x64808F), Reserve: Rgb(0x6A8260));

    private static StyleRule Cover(string layer, byte minZoom, PaletteColor color, params string[] classes) =>
        new(layer, new("class", classes), minZoom, MaxZoom, StylePart.Fill, color);

    private static StyleRule Water(StyleOutline shore, params string[] classes) =>
        new("water", new("class", classes, Tunnel, new("class", "swimming_pool")), 0, MaxZoom, StylePart.Fill, PaletteColor.Water, Outline: shore);

    private static StyleRule Road(byte minZoom, PaletteColor color, WidthStops width, params string[] classes) =>
        new("transportation", new("class", classes, Tunnel), minZoom, MaxZoom, StylePart.Line, color, width);

    // 0xRRGGBB, opaque.
    private static Rgba Rgb(int rgb) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);
}
