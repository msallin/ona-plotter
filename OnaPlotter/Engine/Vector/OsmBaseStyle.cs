using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Vector;

/// <summary>
/// The reference map drawn under the nautical charts from OpenStreetMap data
/// in the OpenMapTiles schema: water, land, what covers it, and roads. No
/// names, no borders.
/// </summary>
public static class OsmBaseStyle
{
    public const string Id = "osm-base";

    /// <summary>The last zoom the tiles have; deeper views stretch
    /// these.</summary>
    private const byte MaxZoom = 14;

    // Bottom to top. A new layer or class is one more line here; the test
    // tile of OsmBaseStyleTests wants a feature for it.
    public static VectorStyle Style { get; } = new(Id,
    [
        new("", new("", []), 0, MaxZoom, StylePart.Fill, PaletteColor.Land),
        Cover("landcover", 0, PaletteColor.Ice, "ice"),
        // Woods lie inside the farmland drawn around them.
        Cover("landcover", 6, PaletteColor.Grass, "grass", "farmland"),
        Cover("landcover", 4, PaletteColor.Wood, "wood"),
        Cover("landcover", 8, PaletteColor.Sand, "sand"),
        Cover("landcover", 8, PaletteColor.Wetland, "wetland"),
        Cover("landuse", 8, PaletteColor.BuiltUp, "residential", "commercial", "industrial", "retail"),
        new("water", new("class", [], "brunnel", "tunnel"), 0, MaxZoom, StylePart.Fill, PaletteColor.Water, Outline: true),
        new("waterway", new("class", ["river", "canal"]), 8, MaxZoom, StylePart.Line, PaletteColor.Water, new(8, 1, MaxZoom, 2)),
        new("transportation", new("class", ["path"], "brunnel", "tunnel"), 12, MaxZoom, StylePart.Line,
            PaletteColor.Path, new(12, 1, MaxZoom, 1), DashPx: 3, GapPx: 2),
        new("transportation", new("class", ["minor", "service", "track"], "brunnel", "tunnel"), 12, MaxZoom, StylePart.Line,
            PaletteColor.RoadMinor, new(12, 1, MaxZoom, 2)),
        MajorRoad(8, new(8, 0.5f, MaxZoom, 3), "primary", "secondary", "tertiary"),
        MajorRoad(5, new(5, 0.75f, MaxZoom, 4), "motorway", "trunk"),
    ]);

    /// <summary>The colours on the page's light theme.</summary>
    public static StylePalette LightPalette { get; } = new(
        Land: Rgb(0xF2EFE9), Water: Rgb(0xAAD3DF), Wood: Rgb(0xC5DDB3), Grass: Rgb(0xDDE9C9), Ice: Rgb(0xF5FAFC),
        Sand: Rgb(0xF3E6BF), Wetland: Rgb(0xCFE2D6), BuiltUp: Rgb(0xE2DDD6), RoadMajor: Rgb(0xF6C77D),
        RoadMajorCasing: Rgb(0xC98F3F), RoadMinor: Rgb(0xBDB6AC), Path: Rgb(0xB5A593));

    /// <summary>The colours in night mode, whose filter dims them as it does
    /// a chart of images. It takes most of the colour away, so the water is
    /// darker than by day, for the shore to be seen.</summary>
    public static StylePalette NightPalette { get; } = LightPalette with { Water = Rgb(0x6C9CB0) };

    /// <summary>The colours on its dark theme.</summary>
    public static StylePalette DarkPalette { get; } = new(
        Land: Rgb(0x2D3237), Water: Rgb(0x11273A), Wood: Rgb(0x2B3D31), Grass: Rgb(0x343E34), Ice: Rgb(0x3A434A),
        Sand: Rgb(0x443F30), Wetland: Rgb(0x28403C), BuiltUp: Rgb(0x3B4048), RoadMajor: Rgb(0x8A6E42),
        RoadMajorCasing: Rgb(0x4B3D27), RoadMinor: Rgb(0x565D65), Path: Rgb(0x5C5348));

    private static StyleRule Cover(string layer, byte minZoom, PaletteColor color, params string[] classes) =>
        new(layer, new("class", classes), minZoom, MaxZoom, StylePart.Fill, color);

    private static StyleRule MajorRoad(byte minZoom, WidthStops width, params string[] classes) =>
        new("transportation", new("class", classes), minZoom, MaxZoom, StylePart.Casing, PaletteColor.RoadMajor, width,
            CasingColor: PaletteColor.RoadMajorCasing, CasingExtraPx: 1);

    // 0xRRGGBB, opaque.
    private static Rgba Rgb(int rgb) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);
}
