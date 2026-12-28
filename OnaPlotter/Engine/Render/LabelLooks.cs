using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Map.Labels;

namespace OnaPlotter.Engine.Render;

/// <summary>
/// How one <see cref="LabelLook"/> is drawn into the label atlas, in CSS px
/// and CSS colours: a rounded box with a fill and an optional border, the
/// text centred in it, one line per <c>'\n'</c>. The first line is the
/// title (<see cref="TitlePx"/>, <see cref="TitleWeight"/>), the others
/// the body. A line is its font size times <see cref="LineHeight"/> tall,
/// the first one at least the body's (the CSS strut of a block whose first
/// line is a larger <c>strong</c>).
/// <para>Colours are CSS strings, resolved against the live theme when the
/// atlas builds (<see cref="IGlBridge.ResolveColor"/>), so a
/// severity border names its token (<c>var(--sev-danger, ...)</c>) and
/// follows the theme.</para>
/// </summary>
public sealed record LabelLookStyle(
    double FontPx,
    int FontWeight,
    double TitlePx,
    int TitleWeight,
    double LineHeight,
    double PaddingXPx,
    double PaddingYPx,
    double BorderPx,
    double RadiusPx,
    string Fill,
    string Text,
    string Border)
{
    /// <summary>Multiplies the alpha of <see cref="Fill"/>: the CSS's
    /// <c>rgba(var(--x-rgb), a)</c>, since a token resolves to a whole
    /// colour.</summary>
    public double FillOpacity { get; init; } = 1;

    /// <summary>The width of the ring round the letters in CSS px, which sets
    /// a text without a box off from what is behind it; 0 for none.</summary>
    public double HaloPx { get; init; }

    /// <summary>The ring's colour.</summary>
    public string Halo { get; init; } = "transparent";

    public bool Italic { get; init; }

    /// <summary>The height of the first line in CSS px.</summary>
    public double FirstLinePx => Math.Max(FontPx, TitlePx) * LineHeight;
}

/// <summary>
/// The label looks of one theme:
/// <list type="bullet">
/// <item><see cref="LabelLook.Name"/>: 11 px in the map font at a line height
/// of 1.5, padding 2 x 6 px, no border, radius 4 px.</item>
/// <item><see cref="LabelLook.CpaDanger"/> and <see cref="LabelLook.CpaWarn"/>:
/// the CPA chips: the title in bold 11.5 px on line 1, the figures at
/// 11 px weight 500 on line 2, line height 1.25, padding 3 x 8 px, a 1 px
/// red (<c>--sev-danger</c>) or amber (<c>--sev-warn</c>) border, radius
/// 4 px.</item>
/// <item><see cref="LabelLook.Vector"/>: the own COG vector's tip label: 10
/// px weight 500 at the map's line height of 1.5, padding 2 x 6 px, a 1 px
/// faint white border, radius 4 px, a dark fill and light blue ink in every
/// theme and type size.</item>
/// <item><see cref="LabelLook.RadarRing"/> and <see cref="LabelLook.RadarRingActive"/>:
/// the radar's range rings: 10 px weight 500, the active one 11 px bold,
/// line height 1, no box, ink from
/// <c>--map-radar-ring-label</c> and <c>--map-radar-ring-label-active</c>
/// (night mode redefines both), ringed in <c>--map-casing</c> (dark charts
/// only; clear elsewhere).</item>
/// <item><see cref="LabelLook.RouteWaypoint"/>: the active route's
/// next-waypoint label: 11 px weight 600 in <c>--map-on-bearing</c> on
/// <c>--map-bearing</c> at 0.92, line height 1.5, padding 2 x 6 px, no border, radius 4 px, in every
/// theme and type size.</item>
/// <item><see cref="LabelLook.EditNumber"/>: the number in a
/// route edit's handle: 11 px bold <c>--map-on-edit</c>, no box, in every theme and type
/// size.</item>
/// <item><see cref="LabelLook.Measure"/>: a measured distance: 11.5 px
/// weight 500, line height 1.3, padding 4 x 10 px, a 1 px border, radius
/// 6 px, in every type size.</item>
/// <item><see cref="LabelLook.RouteLeg"/>: the length of an edited leg:
/// 10.5 px weight 500, line height 1.2, padding 1 x 6 px, a 1 px border
/// (violet on the dark theme), radius 4 px, in every type size.</item>
/// <item><see cref="LabelLook.RangeRing"/>: a distance ring's label:
/// 10 px bold ink with no box in <c>--map-distance-ring-label</c> (night mode
/// redefines it), ringed in the lines' casing where there is one (the box is
/// transparent).</item>
/// <item><see cref="LabelLook.MapCity"/>, <see cref="LabelLook.MapName"/> and
/// <see cref="LabelLook.WaterName"/>: the names of the vector base map: no box,
/// ink in a halo of the land's colour, both from <c>--map-name-*</c> tokens
/// (night mode redefines them); 13 px weight 600 for a city, else 11 px, weight
/// 500 on land and italic on water.</item>
/// <item><see cref="LabelLook.Drift"/>: the drift of a current: as a map name,
/// 11 px weight 600, in the colours of its arrow
/// (<c>--map-current-ink</c>, <c>--map-current-halo</c>) in every theme.</item>
/// </list>
/// Each comes in the dark, light and high-contrast theme (night takes the dark
/// one) and in big type (<see cref="For"/>). High contrast has opaque white boxes
/// with black ink and a 1 px black border (the CPA chips keep their severity's
/// border and ink), and map names in black with a white halo. Spaces collapse as in HTML (<c>glAtlas.js</c>).
/// No look has a drop shadow: it would fall outside the box the placer
/// reserves, and the boxes are opaque or nearly so.
/// <para>When adding a <see cref="LabelLook"/>: add its style to every table
/// here (<see cref="Of"/> is the exhaustive switch the compiler points at).</para>
/// </summary>
public sealed class LabelLooks
{
    /// <summary>Doubles per look in the table the renderer reads
    /// (<see cref="WriteTable"/>): font px, font weight, title px, title
    /// weight, line height, padding x, padding y, border, radius, then the
    /// fill, text and border colours as <see cref="Rgba.Packed"/> words, the halo
    /// px, the halo's colour, and 1 for italic.</summary>
    public const int Stride = 15;

    /// <summary>Looks in the table, one per <see cref="LabelLook"/> value.</summary>
    public const int Count = LabelLookSet.Count;

    /// <summary>The map font.</summary>
    public const string MapFontFamily = "\"Helvetica Neue\", Arial, Helvetica, sans-serif";

    // The name's line height and the chip's.
    private const double NameLineHeight = 1.5;
    private const double ChipLineHeight = 1.25;

    // .map-container.big-type: the pill at 14 px, line height 1.15, padding
    // 3 x 7; the chip at 14 px with a 15.5 px title, padding 5 x 10.
    private const double BigNameLineHeight = 1.15;

    private static LabelLookStyle Name(string fill, string text, bool big) => big
        ? new(14, 400, 14, 400, BigNameLineHeight, 7, 3, 0, 4, fill, text, "transparent")
        : new(11, 400, 11, 400, NameLineHeight, 6, 2, 0, 4, fill, text, "transparent");

    // High contrast's name pill: the same with a border.
    private static LabelLookStyle BorderedName(string fill, string text, string border, bool big) =>
        Name(fill, text, big) with { BorderPx = 1, Border = border };

    private static LabelLookStyle Chip(string fill, string text, string border, bool big) => big
        ? new(14, 500, 15.5, 700, ChipLineHeight, 10, 5, 1, 4, fill, text, border)
        : new(11, 500, 11.5, 700, ChipLineHeight, 8, 3, 1, 4, fill, text, border);

    private static readonly LabelLookStyle VectorPill =
        new(10, 500, 10, 500, NameLineHeight, 6, 2, 1, 4, "rgba(30, 34, 44, 0.85)", "#93c5fd", "rgba(255, 255, 255, 0.08)");

    // A distance ring's label, no box: the halo's room is the clear edge
    // that gives the look's empty pill (a pending label) a size, and the line
    // height leaves the box 15 px high with it. Ink and halo as a radar
    // ring's.
    private static readonly LabelLookStyle RangeRingLabel =
        new(10, 600, 10, 600, 1.2, 0, 0, 0, 0, "transparent", "var(--map-distance-ring-label, #cbd5e1)", "transparent")
        { HaloPx = 1.5, Halo = "var(--map-casing, transparent)" };

    // Line height 1, no box, the same clear edge; the active ring's label
    // heavier. Ink from the theme's (and night mode's) tokens, ringed in the
    // lines' casing where the theme has one.
    private static LabelLookStyle RadarRing(double px, int weight, string ink) =>
        new(px, weight, px, weight, 1, 1, 0, 0, 0, "transparent", ink, "transparent")
        { HaloPx = 1.5, Halo = "var(--map-casing, transparent)" };

    private static readonly LabelLookStyle RadarRingLabel = RadarRing(10, 500, "var(--map-radar-ring-label, #94a3b8)");

    private static readonly LabelLookStyle RadarRingActiveLabel =
        RadarRing(11, 700, "var(--map-radar-ring-label-active, #e2e8f0)");

    // One style for every theme and type size; its fill follows the token.
    private static readonly LabelLookStyle RouteWaypointLabel =
        new(11, 600, 11, 600, NameLineHeight, 6, 2, 0, 4, "var(--map-bearing, #06b6d4)", "var(--map-on-bearing, #0f172a)", "transparent") { FillOpacity = 0.92 };

    private static readonly LabelLookStyle EditNumberLabel =
        new(11, 700, 11, 700, 1, 1, 0, 0, 0, "transparent", "var(--map-on-edit, #0f172a)", "transparent");

    private const string HighContrastInk = "var(--map-label-ink, #000000)", HighContrastEdge = "var(--map-label-edge, #000000)";

    private static LabelLookStyle MeasurePanel(string fill, string text, string border) =>
        new(11.5, 500, 11.5, 500, 1.3, 10, 4, 1, 6, fill, text, border);

    private static LabelLookStyle RouteLegPanel(string fill, string text, string border) =>
        new(10.5, 500, 10.5, 500, 1.2, 6, 1, 1, 4, fill, text, border);

    private static LabelLookStyle OnMap(double px, int weight, string text, string halo, bool italic = false) =>
        new(px, weight, px, weight, 1.2, 1, 0, 0, 0, "transparent", text, "transparent") { HaloPx = 1.5, Halo = halo, Italic = italic };

    private const string DarkInk = "var(--map-name-ink, #e6dfcb)", DarkWaterInk = "var(--map-name-water-ink, #9cc3db)",
        DarkHalo = "var(--map-name-halo, rgba(20, 24, 28, 0.8))";

    private const string LightInk = "var(--map-name-ink, #2b2b2b)", LightWaterInk = "var(--map-name-water-ink, #24516e)",
        LightHalo = "var(--map-name-halo, rgba(255, 250, 235, 0.85))";

    private const string HighContrastMapInk = "var(--map-name-ink, #000000)",
        HighContrastWaterInk = "var(--map-name-water-ink, #000000)", HighContrastHalo = "var(--map-name-halo, #ffffff)";

    // The same in every theme, as its arrow.
    private static LabelLookStyle DriftFigure(bool big) => OnMap(big ? 13.5 : 11, 600, "var(--map-current-ink, #6d28d9)",
        "var(--map-current-halo, rgba(255, 255, 255, 0.85))");

    private static LabelLooks DarkOf(bool big) => new(MapFontFamily,
        Name("rgb(15, 18, 25)", "#cbd5e1", big),
        Chip("rgba(10, 12, 18, 0.88)", "#fecaca", "var(--sev-danger, #ef4444)", big),
        Chip("rgba(10, 12, 18, 0.88)", "#fde68a", "var(--sev-warn, #f59e0b)", big),
        VectorPill,
        RangeRingLabel,
        RadarRingLabel,
        RadarRingActiveLabel,
        RouteWaypointLabel,
        EditNumberLabel,
        MeasurePanel("rgba(30, 34, 44, 0.92)", "var(--map-label-ink, #e2e8f0)", "rgba(255, 255, 255, 0.12)"),
        RouteLegPanel("rgba(15, 17, 22, 0.82)", "var(--map-label-ink, #e2e8f0)", "rgba(167, 139, 250, 0.35)"),
        OnMap(big ? 16 : 13, 600, DarkInk, DarkHalo),
        OnMap(big ? 13.5 : 11, 500, DarkInk, DarkHalo),
        OnMap(big ? 13.5 : 11, 400, DarkWaterInk, DarkHalo, italic: true),
        DriftFigure(big));

    private static LabelLooks LightOf(bool big) => new(MapFontFamily,
        Name("#ffffff", "#1e293b", big),
        Chip("rgba(255, 255, 255, 0.92)", "#991b1b", "var(--sev-danger, #b91c1c)", big),
        Chip("rgba(255, 255, 255, 0.92)", "#92400e", "var(--sev-warn, #b45309)", big),
        VectorPill,
        RangeRingLabel,
        RadarRingLabel,
        RadarRingActiveLabel,
        RouteWaypointLabel,
        EditNumberLabel,
        MeasurePanel("rgba(255, 255, 255, 0.96)", "var(--map-label-ink, #0f172a)", "var(--map-label-edge, #94a3b8)"),
        RouteLegPanel("rgba(255, 255, 255, 0.92)", "var(--map-label-ink, #0f172a)", "var(--map-label-edge, #94a3b8)"),
        OnMap(big ? 16 : 13, 600, LightInk, LightHalo),
        OnMap(big ? 13.5 : 11, 500, LightInk, LightHalo),
        OnMap(big ? 13.5 : 11, 400, LightWaterInk, LightHalo, italic: true),
        DriftFigure(big));

    private static LabelLooks HighContrastOf(bool big) => new(MapFontFamily,
        BorderedName("#ffffff", "#000000", HighContrastEdge, big),
        Chip("#ffffff", "#7f0012", "var(--sev-danger, #7f0012)", big),
        Chip("#ffffff", "#5a2e00", "var(--sev-warn, #5a2e00)", big),
        VectorPill with { Fill = "#ffffff", Text = "#000000", Border = HighContrastEdge },
        RangeRingLabel,
        RadarRingLabel,
        RadarRingActiveLabel,
        RouteWaypointLabel,
        EditNumberLabel,
        MeasurePanel("#ffffff", HighContrastInk, HighContrastEdge),
        RouteLegPanel("#ffffff", HighContrastInk, HighContrastEdge),
        OnMap(big ? 16 : 13, 600, HighContrastMapInk, HighContrastHalo),
        OnMap(big ? 13.5 : 11, 500, HighContrastMapInk, HighContrastHalo),
        OnMap(big ? 13.5 : 11, 400, HighContrastWaterInk, HighContrastHalo, italic: true),
        DriftFigure(big));

    /// <summary>The default (dark) theme: a dark pill, light ink.</summary>
    public static LabelLooks Dark { get; } = DarkOf(big: false);

    /// <summary><c>.theme-effective-light</c>: a white pill, slate ink, and
    /// the darker red and amber ink that passes AA on white.</summary>
    public static LabelLooks Light { get; } = LightOf(big: false);

    /// <summary><see cref="Dark"/> under <c>.map-container.big-type</c>.</summary>
    public static LabelLooks DarkBigType { get; } = DarkOf(big: true);

    /// <summary><see cref="Light"/> under <c>.map-container.big-type</c>.</summary>
    public static LabelLooks LightBigType { get; } = LightOf(big: true);

    /// <summary><c>.theme-high-contrast</c>: white boxes, black ink.</summary>
    public static LabelLooks HighContrast { get; } = HighContrastOf(big: false);

    /// <summary><see cref="HighContrast"/> under <c>.map-container.big-type</c>.</summary>
    public static LabelLooks HighContrastBigType { get; } = HighContrastOf(big: true);

    /// <summary>The looks for a theme and type size. Night takes the dark ones,
    /// whose colour tokens it redefines.</summary>
    public static LabelLooks For(ChartThemeKind kind, bool bigType) => kind switch
    {
        ChartThemeKind.Light => bigType ? LightBigType : Light,
        ChartThemeKind.HighContrast => bigType ? HighContrastBigType : HighContrast,
        ChartThemeKind.Dark or ChartThemeKind.Night => bigType ? DarkBigType : Dark,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown chart theme"),
    };

    public LabelLooks(string fontFamily, LabelLookStyle name, LabelLookStyle cpaDanger, LabelLookStyle cpaWarn,
        LabelLookStyle vector, LabelLookStyle rangeRing, LabelLookStyle radarRing, LabelLookStyle radarRingActive,
        LabelLookStyle routeWaypoint, LabelLookStyle editNumber, LabelLookStyle measure, LabelLookStyle routeLeg,
        LabelLookStyle mapCity, LabelLookStyle mapName, LabelLookStyle waterName, LabelLookStyle drift)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fontFamily);
        FontFamily = fontFamily;
        NameStyle = name ?? throw new ArgumentNullException(nameof(name));
        CpaDangerStyle = cpaDanger ?? throw new ArgumentNullException(nameof(cpaDanger));
        CpaWarnStyle = cpaWarn ?? throw new ArgumentNullException(nameof(cpaWarn));
        VectorStyle = vector ?? throw new ArgumentNullException(nameof(vector));
        RangeRingStyle = rangeRing ?? throw new ArgumentNullException(nameof(rangeRing));
        RadarRingStyle = radarRing ?? throw new ArgumentNullException(nameof(radarRing));
        RadarRingActiveStyle = radarRingActive ?? throw new ArgumentNullException(nameof(radarRingActive));
        RouteWaypointStyle = routeWaypoint ?? throw new ArgumentNullException(nameof(routeWaypoint));
        EditNumberStyle = editNumber ?? throw new ArgumentNullException(nameof(editNumber));
        MeasureStyle = measure ?? throw new ArgumentNullException(nameof(measure));
        RouteLegStyle = routeLeg ?? throw new ArgumentNullException(nameof(routeLeg));
        MapCityStyle = mapCity ?? throw new ArgumentNullException(nameof(mapCity));
        MapNameStyle = mapName ?? throw new ArgumentNullException(nameof(mapName));
        WaterNameStyle = waterName ?? throw new ArgumentNullException(nameof(waterName));
        DriftStyle = drift ?? throw new ArgumentNullException(nameof(drift));
    }

    public string FontFamily { get; }

    public LabelLookStyle NameStyle { get; }

    public LabelLookStyle CpaDangerStyle { get; }

    public LabelLookStyle CpaWarnStyle { get; }

    public LabelLookStyle VectorStyle { get; }

    public LabelLookStyle RangeRingStyle { get; }

    public LabelLookStyle RadarRingStyle { get; }

    public LabelLookStyle RadarRingActiveStyle { get; }

    public LabelLookStyle RouteWaypointStyle { get; }

    public LabelLookStyle EditNumberStyle { get; }

    public LabelLookStyle MeasureStyle { get; }

    public LabelLookStyle RouteLegStyle { get; }

    public LabelLookStyle MapCityStyle { get; }

    public LabelLookStyle MapNameStyle { get; }

    public LabelLookStyle WaterNameStyle { get; }

    public LabelLookStyle DriftStyle { get; }

    /// <exception cref="ArgumentOutOfRangeException">An undefined look.</exception>
    public LabelLookStyle Of(LabelLook look) => look switch
    {
        LabelLook.Name => NameStyle,
        LabelLook.CpaDanger => CpaDangerStyle,
        LabelLook.CpaWarn => CpaWarnStyle,
        LabelLook.Vector => VectorStyle,
        LabelLook.RangeRing => RangeRingStyle,
        LabelLook.RadarRing => RadarRingStyle,
        LabelLook.RadarRingActive => RadarRingActiveStyle,
        LabelLook.RouteWaypoint => RouteWaypointStyle,
        LabelLook.EditNumber => EditNumberStyle,
        LabelLook.Measure => MeasureStyle,
        LabelLook.RouteLeg => RouteLegStyle,
        LabelLook.MapCity => MapCityStyle,
        LabelLook.MapName => MapNameStyle,
        LabelLook.WaterName => WaterNameStyle,
        LabelLook.Drift => DriftStyle,
        _ => throw new ArgumentOutOfRangeException(nameof(look), look, "unknown label look"),
    };

    /// <summary>
    /// Conservative metrics of <paramref name="look"/> for the placer's
    /// estimate of a text not measured yet: the first line's height, a
    /// widest advance of 1.25 em of the larger font (wider than any Latin,
    /// Greek or Cyrillic glyph and than a full-width one; a rare wider glyph,
    /// such as U+FDFD, makes the estimate short until the text is measured,
    /// which is that same frame), and the padding
    /// with the border and the halo plus 1 px, which covers the rounding of the box up to
    /// whole device pixels at any ratio of 0.5 and above.
    /// </summary>
    public LabelLookMetrics MetricsOf(LabelLook look)
    {
        var s = Of(look);
        double em = Math.Max(s.FontPx, s.TitlePx);
        return new LabelLookMetrics((float)s.FirstLinePx, (float)(1.25 * em),
            (float)(s.PaddingXPx + s.BorderPx + s.HaloPx + 1), (float)(s.PaddingYPx + s.BorderPx + s.HaloPx + 1));
    }

    /// <summary>Writes the renderer's look table (<see cref="Stride"/>
    /// doubles per look, in <see cref="LabelLook"/> order) into
    /// <paramref name="table"/>, in the colours of <paramref name="theme"/>.</summary>
    public void WriteTable(Span<double> table, ChartTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        for (int look = 0; look < Count; look++)
        {
            var s = Of((LabelLook)look);
            var d = table.Slice(look * Stride, Stride);
            d[0] = s.FontPx;
            d[1] = s.FontWeight;
            d[2] = s.TitlePx;
            d[3] = s.TitleWeight;
            d[4] = s.LineHeight;
            d[5] = s.PaddingXPx;
            d[6] = s.PaddingYPx;
            d[7] = s.BorderPx;
            d[8] = s.RadiusPx;
            d[9] = theme.Color(s.Fill).WithOpacity(s.FillOpacity).Packed;
            d[10] = theme.Color(s.Text).Packed;
            d[11] = theme.Color(s.Border).Packed;
            d[12] = s.HaloPx;
            d[13] = theme.Color(s.Halo).Packed;
            d[14] = s.Italic ? 1 : 0;
        }
    }
}
