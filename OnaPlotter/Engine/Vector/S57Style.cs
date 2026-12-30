using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using static OnaPlotter.Engine.Render.Rgba;

namespace OnaPlotter.Engine.Vector;

/// <summary>The colours of <see cref="S57Style"/>, at their places in its
/// palettes.</summary>
// A new colour also needs its value in every palette there.
public enum S57Color : byte
{
    /// <summary>Water from 9.1 m.</summary>
    Deep,
    /// <summary>From 5 m.</summary>
    Medium,
    /// <summary>From 1.8 m.</summary>
    Shallow,
    /// <summary>From 0 m, and water of unknown depth.</summary>
    VeryShallow,
    Drying,
    Land,
    Unsurveyed, UnsurveyedEdge,
    /// <summary>Lakes, rivers and canals without depths: greyer than any depth, and
    /// at least as shallow as <see cref="VeryShallow"/> looks.</summary>
    InlandWater,
    /// <summary>The area of a wreck, an obstruction or a sunken structure under
    /// water.</summary>
    Hazard, HazardEdge,
    Structure, StructureEdge,
    Contour, DredgedEdge, Coast,
    /// <summary>The lines over what is drawn larger than its data are made
    /// for.</summary>
    Enlarged,
}

/// <summary>
/// Electronic navigational charts (S-57) as vector tiles, whose layers and
/// tags are named as the standard's objects and attributes: depth areas in
/// shades, their contours, land, coast and what is built on it. Piles and the like
/// that are points are plain dots. Buoys, beacons, lights, wrecks, rocks,
/// obstructions and islets, and the soundings, are marks and figures over the
/// tiles (<see cref="S57MarkReader"/>). Areas that say what is allowed are not
/// drawn.
///
/// <para><b>Shallow on top.</b> A tile can have charts of several scales one
/// over the other, in no order and without a word of which is which. So the
/// deepest shade is painted first, shallower ones over it, then what dries and
/// the land: no place looks deeper than any chart of the tile says. For this
/// the order of the rules is enough.</para>
///
/// <para><b>The shades.</b> The steps (1.8, 5 and 9.1 m) go with charts in feet,
/// which have 1.8, 3.6, 5.4 and 9.1 m, and with those in metres. Without a
/// depth the shade is the shallowest. They say how deep it is, not where a boat
/// may go.</para>
///
/// <para><b>Opaque.</b> Mixed with what lies below, a shade would be another
/// one. And where a tile has an area, a coarser one that lies under it is
/// hidden, so every area here is filled but those one looks under: of a bridge and
/// of a fish trap or marine farm.</para>
/// </summary>
public static class S57Style
{
    public const string Id = "s57";

    /// <summary>The least depths, in metres, of the shades but the shallowest
    /// (class remarks).</summary>
    public const float ShallowFromM = 1.8f, MediumFromM = 5, DeepFromM = 9.1f;

    // Of the tiles; a chart ends wherever its maker let it.
    private const byte MaxZoom = TilePyramid.MaxTileZoom;

    private static readonly StyleMatch All = new("", []);

    // Bottom to top. A feature takes the first rule that matches it.
    public static VectorStyle Style { get; } = new(Id,
    [
        .. Depths(DeepFromM, float.PositiveInfinity, S57Color.Deep),
        .. Depths(MediumFromM, DeepFromM, S57Color.Medium),
        .. Depths(ShallowFromM, MediumFromM, S57Color.Shallow),
        Area("UNSARE", S57Color.Unsurveyed, Dashed(S57Color.UnsurveyedEdge, 6, 4)),
        .. Depths(0, ShallowFromM, S57Color.VeryShallow, orMissing: true),
        // What always lies under water, or nobody says: below what dries and the
        // land, which are shallower still. Its edge lies over both.
        .. Lying(3, 4, S57Color.Hazard),
        .. Lying(5, 6, S57Color.Hazard),
        .. Hazards(new(6, float.PositiveInfinity, OrMissing: true), S57Color.Hazard),
        .. Depths(float.NegativeInfinity, 0, S57Color.Drying),
        .. Lying(4, 5, S57Color.Drying),
        Line("DEPCNT", S57Color.Contour, 0.75f),
        Area("LNDARE", S57Color.Land),
        // A chart has them over its own land. They can also lie over the depths of
        // another chart in the tile, which is why they look so shallow.
        Area("LAKARE", S57Color.InlandWater),
        Area("RIVERS", S57Color.InlandWater),
        Area("CANALS", S57Color.InlandWater),
        Line("SLCONS", S57Color.StructureEdge, 1.5f) with { Match = WaterLevel(new(3, 6)), DashPx = 5, GapPx = 3 },
        Line("OBSTRN", S57Color.HazardEdge, HazardEdge.Width.Width0) with
        {
            Match = WaterLevel(new(3, float.PositiveInfinity, OrMissing: true)), DashPx = HazardEdge.DashPx, GapPx = HazardEdge.GapPx,
        },
        // And the wrecks and obstructions that are left are always dry.
        .. Structures("OBSTRN", "WRECKS", "SLCONS", "PONTON", "DAMCON", "CAUSWY", "OFSPLF", "FLODOC", "HULKES", "DRYDOC", "PYLONS", "MORFAC", "DYKCON", "GATCON"),
        Line("CONVYR", S57Color.StructureEdge, 1.25f),
        Line("CBLOHD", S57Color.StructureEdge, 1) with { DashPx = 8, GapPx = 4 },
        Line("PIPOHD", S57Color.StructureEdge, 1) with { DashPx = 8, GapPx = 4 },
        // The water under a bridge, and between the stakes of a fish trap or a
        // marine farm, is still to be seen.
        Border("BRIDGE", S57Color.StructureEdge, 1.25f),
        Line("BRIDGE", S57Color.StructureEdge, 2),
        Border("FSHFAC", S57Color.StructureEdge, 1) with { DashPx = 3, GapPx = 3 },
        Line("FSHFAC", S57Color.StructureEdge, 1) with { DashPx = 3, GapPx = 3 },
        Border("MARCUL", S57Color.StructureEdge, 1) with { DashPx = 3, GapPx = 3 },
        Line("MARCUL", S57Color.StructureEdge, 1) with { DashPx = 3, GapPx = 3 },
        // An islet too narrow for an area.
        Line("LNDARE", S57Color.Coast, 2.5f),
        Line("COALNE", S57Color.Coast, 1.5f),
        // Too small on the chart for an area or a line, and still in the way of a
        // boat, so over everything.
        .. Dots(S57Color.StructureEdge, 3.5f, "PILPNT", "MORFAC", "OFSPLF", "PYLONS", "SLCONS", "PONTON", "HULKES", "FSHFAC", "MARCUL"),
    ]);

    /// <summary>The colours on the page's light theme: the deeper the water, the
    /// nearer to white.</summary>
    public static StylePalette LightPalette { get; } = Palette(
        Deep: FromRgb(0xF4FAFD), Medium: FromRgb(0xCDE5F5), Shallow: FromRgb(0xA3CFEF), VeryShallow: FromRgb(0x72B2E4),
        Drying: FromRgb(0x94BF96), Land: FromRgb(0xEBD79C), Unsurveyed: FromRgb(0xA3ADB6), UnsurveyedEdge: FromRgb(0x5F6A74),
        InlandWater: FromRgb(0x93ABB8), Hazard: FromRgb(0x6AABDD), HazardEdge: FromRgb(0x0C1114),
        Structure: FromRgb(0xC8A276), StructureEdge: FromRgb(0x5A4126), Contour: FromRgb(0x7F97A8), DredgedEdge: FromRgb(0x5E7686), Coast: FromRgb(0x27323A), Enlarged: FromRgb(0x66707A));

    /// <summary>The colours on its dark theme: the deeper the water, the nearer to
    /// black.</summary>
    public static StylePalette DarkPalette { get; } = Palette(
        Deep: FromRgb(0x0A0F13), Medium: FromRgb(0x10324F), Shallow: FromRgb(0x185080), VeryShallow: FromRgb(0x2B78B8),
        Drying: FromRgb(0x4C7F56), Land: FromRgb(0x6E6139), Unsurveyed: FromRgb(0x525C66), UnsurveyedEdge: FromRgb(0x98A3AD),
        InlandWater: FromRgb(0x748794), Hazard: FromRgb(0x3280BE), HazardEdge: FromRgb(0xE8EEF2),
        Structure: FromRgb(0x7A5A40), StructureEdge: FromRgb(0xD0B27E), Contour: FromRgb(0x55748A), DredgedEdge: FromRgb(0x7F9BAD), Coast: FromRgb(0xC9D3D9), Enlarged: FromRgb(0xB0BAC1));

    /// <summary>The colours on its high-contrast theme, for a screen in the sun:
    /// white deep water, saturated shades with a wide step between them, black
    /// lines, and ground that a black figure reads on.</summary>
    public static StylePalette HighContrastPalette { get; } = Palette(
        Deep: FromRgb(0xFFFFFF), Medium: FromRgb(0xB6DCFA), Shallow: FromRgb(0x7ABAF3), VeryShallow: FromRgb(0x429AE8),
        Drying: FromRgb(0x54A351), Land: FromRgb(0xFFD24A), Unsurveyed: FromRgb(0x969696), UnsurveyedEdge: FromRgb(0x303030),
        InlandWater: FromRgb(0x6E8D9E), Hazard: FromRgb(0x3E98E8), HazardEdge: FromRgb(0x000000),
        Structure: FromRgb(0xC99A62), StructureEdge: FromRgb(0x000000), Contour: FromRgb(0x2F4A5E), DredgedEdge: FromRgb(0x1F3342), Coast: FromRgb(0x000000), Enlarged: FromRgb(0x2A2F33));

    /// <summary>The colours in night mode. Its filter leaves brightness only, so
    /// here the shades are steps of it, from the deep water up to the land, and
    /// what nobody knows the depth of is as bright as shallow water.</summary>
    public static StylePalette NightPalette { get; } = Palette(
        Deep: FromRgb(0x3C4A54), Medium: FromRgb(0x5A6E7C), Shallow: FromRgb(0x76909F), VeryShallow: FromRgb(0x92AFC0),
        Drying: FromRgb(0xB4C8B4), Land: FromRgb(0xE6DCC0), Unsurveyed: FromRgb(0xA2BAC4), UnsurveyedEdge: FromRgb(0x1A1E20),
        InlandWater: FromRgb(0x9AB2BD), Hazard: FromRgb(0x93B0C1), HazardEdge: FromRgb(0x010101),
        Structure: FromRgb(0xA08A6A), StructureEdge: FromRgb(0x120C06), Contour: FromRgb(0x222A30), DredgedEdge: FromRgb(0x11161A), Coast: FromRgb(0x000000), Enlarged: FromRgb(0x080A0B));

    /// <summary>The chart. The zooms at which its marks come in were chosen for
    /// tiles 256 CSS px wide.</summary>
    public static VectorChartStyle Chart { get; } = new()
    {
        Rules = Style,
        Light = LightPalette,
        Dark = DarkPalette,
        HighContrast = HighContrastPalette,
        Night = NightPalette,
        ZoomOffset = 0,
        Missing = MissingTile.Coarser,
        MayFade = false,
        EnlargedLine = (byte)S57Color.Enlarged,
        HasMarks = true,
    };

    // In the order of S57Color.
    private static StylePalette Palette(Rgba Deep, Rgba Medium, Rgba Shallow, Rgba VeryShallow, Rgba Drying, Rgba Land,
        Rgba Unsurveyed, Rgba UnsurveyedEdge, Rgba InlandWater, Rgba Hazard, Rgba HazardEdge,
        Rgba Structure, Rgba StructureEdge, Rgba Contour, Rgba DredgedEdge, Rgba Coast, Rgba Enlarged) =>
        new([Deep, Medium, Shallow, VeryShallow, Drying, Land, Unsurveyed, UnsurveyedEdge, InlandWater, Hazard, HazardEdge,
            Structure, StructureEdge, Contour, DredgedEdge, Coast, Enlarged]);

    // Depth areas and dredged ones whose least depth is in a range, in metres;
    // what dries has a negative one.
    private static StyleRule[] Depths(float from, float below, S57Color color, bool orMissing = false)
    {
        var match = new StyleMatch("DRVAL1", []) { Range = new(from, below, orMissing) };
        return
        [
            Area("DEPARE", color) with { Match = match },
            Area("DRGARE", color, Dashed(S57Color.DredgedEdge, 6, 4)) with { Match = match },
        ];
    }

    // Areas by how they lie to the water (WATLEV): 1 and 2 are dry at high water,
    // 3 is always under it, 4 covers and uncovers, 5 is awash, 6 floods at times, 7
    // floats. Without one a wreck counts as under water and a structure as
    // above it.
    private static StyleRule[] Lying(float from, float below, S57Color color) =>
    [
        .. Hazards(new(from, below), color),
        Area("SLCONS", color, Dashed(S57Color.StructureEdge, 5, 3)) with { Match = WaterLevel(new(from, below)) },
    ];

    private static StyleRule[] Hazards(StyleRange waterLevel, S57Color color) =>
    [
        Area("OBSTRN", color, HazardEdge) with { Match = WaterLevel(waterLevel) },
        Area("WRECKS", color, HazardEdge) with { Match = WaterLevel(waterLevel) },
    ];

    private static StyleMatch WaterLevel(StyleRange range) => new("WATLEV", []) { Range = range };

    private static IEnumerable<StyleRule> Structures(params string[] layers) => layers.SelectMany(layer => new[]
    {
        Area(layer, S57Color.Structure, new StyleOutline((byte)S57Color.StructureEdge, Always(1))),
        Line(layer, S57Color.StructureEdge, 1.5f),
    });

    // Close dots.
    private static StyleOutline HazardEdge => new((byte)S57Color.HazardEdge, Always(1.75f), DashPx: 2, GapPx: 3);

    private static StyleOutline Dashed(S57Color color, float dashPx, float gapPx) => new((byte)color, Always(1), DashPx: dashPx, GapPx: gapPx);

    private static StyleRule Area(string layer, S57Color color, StyleOutline? outline = null) =>
        new(layer, All, 0, MaxZoom, StylePart.Fill, (byte)color, Outline: outline);

    private static StyleRule Line(string layer, S57Color color, float width) =>
        new(layer, All, 0, MaxZoom, StylePart.Line, (byte)color, Always(width));

    private static StyleRule Border(string layer, S57Color color, float width) =>
        Line(layer, color, width) with { Part = StylePart.Border };

    private static IEnumerable<StyleRule> Dots(S57Color color, float width, params string[] layers) =>
        layers.Select(layer => Line(layer, color, width) with { Part = StylePart.Dot });

    private static WidthStops Always(float width) => new(0, width, 1, width);
}
