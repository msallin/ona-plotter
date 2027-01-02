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
/// The label looks of one theme and type size (<see cref="For"/>). Night takes
/// the dark ones and redefines the colour tokens they name.
/// <list type="bullet">
/// <item>The vector's tip (but in high contrast), the ring labels, the active
/// waypoint, an edit handle's number and a current's drift have one style:
/// what differs between the themes is in the colour tokens they name.</item>
/// <item>Big type enlarges the names, the CPA chips, the map's names and the
/// drift; the other looks have one size.</item>
/// <item>High contrast has opaque white boxes with black ink and a black
/// border (the CPA chips keep their severity's border and ink), and black map
/// names in a white halo.</item>
/// </list>
/// Spaces collapse as in HTML (<c>glAtlas.js</c>). No look has a drop shadow:
/// it would fall outside the box the placer reserves, and the boxes are opaque
/// or nearly so.
/// <para>When adding a <see cref="LabelLook"/>: give it an arm in every theme,
/// or one in <see cref="CommonStyle"/>. Without one the first use of this class
/// throws, and with it every test of the engine.</para>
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

    private const double NameLineHeight = 1.5;
    private const double BigNameLineHeight = 1.15;
    private const double ChipLineHeight = 1.25;

    // The box the dark looks write into, opaque: each look sets how much of the
    // chart shows through. Night takes these looks, and reddens them by token.
    private const string TagBg = "var(--map-tag-bg, rgb(15, 18, 25))";

    private const string DarkPanelInk = "var(--map-label-ink, #e2e8f0)";
    private const string DarkInk = "var(--map-name-ink, #e6dfcb)", DarkWaterInk = "var(--map-name-water-ink, #9cc3db)",
        DarkHalo = "var(--map-name-halo, rgba(20, 24, 28, 0.8))";

    private const string LightPanelInk = "var(--map-label-ink, #0f172a)", LightPanelEdge = "var(--map-label-edge, #94a3b8)";
    private const string LightInk = "var(--map-name-ink, #2b2b2b)", LightWaterInk = "var(--map-name-water-ink, #24516e)",
        LightHalo = "var(--map-name-halo, rgba(255, 250, 235, 0.85))";

    private const string HighContrastPanelInk = "var(--map-label-ink, #000000)",
        HighContrastPanelEdge = "var(--map-label-edge, #000000)";
    private const string HighContrastInk = "var(--map-name-ink, #000000)",
        HighContrastWaterInk = "var(--map-name-water-ink, #000000)", HighContrastHalo = "var(--map-name-halo, #ffffff)";

    private readonly LabelLookStyle[] _styles = new LabelLookStyle[Count];

    private LabelLooks(Func<LabelLook, LabelLookStyle> styleOf)
    {
        for (int look = 0; look < Count; look++) _styles[look] = styleOf((LabelLook)look);
    }

    private static LabelLookStyle DarkStyle(LabelLook look, bool big) => look switch
    {
        LabelLook.Name => Name(TagBg, "var(--map-tag-ink, #cbd5e1)", big),
        LabelLook.CpaDanger => Chip(TagBg, "#fecaca", "var(--sev-danger, #ef4444)", big) with { FillOpacity = 0.88 },
        LabelLook.CpaWarn => Chip(TagBg, "#fde68a", "var(--sev-warn, #f59e0b)", big) with { FillOpacity = 0.88 },
        LabelLook.Measure => MeasurePanel(TagBg, DarkPanelInk, "rgba(255, 255, 255, 0.12)") with { FillOpacity = 0.92 },
        LabelLook.RouteLeg => RouteLegPanel(TagBg, DarkPanelInk, "var(--map-tag-edge, rgba(167, 139, 250, 0.35))")
            with { FillOpacity = 0.82 },
        LabelLook.MapCity => City(DarkInk, DarkHalo, big),
        LabelLook.MapName => PlaceName(DarkInk, DarkHalo, big),
        LabelLook.WaterName => WaterName(DarkWaterInk, DarkHalo, big),
        _ => CommonStyle(look, big),
    };

    private static LabelLookStyle LightStyle(LabelLook look, bool big) => look switch
    {
        LabelLook.Name => Name("#ffffff", "#1e293b", big),
        LabelLook.CpaDanger => Chip("rgba(255, 255, 255, 0.92)", "#991b1b", "var(--sev-danger, #b91c1c)", big),
        LabelLook.CpaWarn => Chip("rgba(255, 255, 255, 0.92)", "#92400e", "var(--sev-warn, #b45309)", big),
        LabelLook.Measure => MeasurePanel("rgba(255, 255, 255, 0.96)", LightPanelInk, LightPanelEdge),
        LabelLook.RouteLeg => RouteLegPanel("rgba(255, 255, 255, 0.92)", LightPanelInk, LightPanelEdge),
        LabelLook.MapCity => City(LightInk, LightHalo, big),
        LabelLook.MapName => PlaceName(LightInk, LightHalo, big),
        LabelLook.WaterName => WaterName(LightWaterInk, LightHalo, big),
        _ => CommonStyle(look, big),
    };

    private static LabelLookStyle HighContrastStyle(LabelLook look, bool big) => look switch
    {
        LabelLook.Name => Name("#ffffff", "#000000", big) with { BorderPx = 1, Border = HighContrastPanelEdge },
        LabelLook.CpaDanger => Chip("#ffffff", "#7f0012", "var(--sev-danger, #7f0012)", big),
        LabelLook.CpaWarn => Chip("#ffffff", "#5a2e00", "var(--sev-warn, #5a2e00)", big),
        LabelLook.Vector => CommonStyle(look, big) with
        {
            Fill = "#ffffff", FillOpacity = 1, Text = "#000000", Border = HighContrastPanelEdge,
        },
        LabelLook.Measure => MeasurePanel("#ffffff", HighContrastPanelInk, HighContrastPanelEdge),
        LabelLook.RouteLeg => RouteLegPanel("#ffffff", HighContrastPanelInk, HighContrastPanelEdge),
        LabelLook.MapCity => City(HighContrastInk, HighContrastHalo, big),
        LabelLook.MapName => PlaceName(HighContrastInk, HighContrastHalo, big),
        LabelLook.WaterName => WaterName(HighContrastWaterInk, HighContrastHalo, big),
        _ => CommonStyle(look, big),
    };

    // The looks a theme does not set itself.
    private static LabelLookStyle CommonStyle(LabelLook look, bool big) => look switch
    {
        LabelLook.Vector =>
            new(10, 500, 10, 500, NameLineHeight, 6, 2, 1, 4, TagBg, "var(--map-tag-accent, #93c5fd)", "rgba(255, 255, 255, 0.08)")
            { FillOpacity = 0.85 },
        LabelLook.RangeRing => RingLabel(10, 600, 1.2, 0, "var(--map-distance-ring-label, #cbd5e1)"),
        LabelLook.RadarRing => RingLabel(10, 500, 1, 1, "var(--map-radar-ring-label, #94a3b8)"),
        LabelLook.RadarRingActive => RingLabel(11, 700, 1, 1, "var(--map-radar-ring-label-active, #e2e8f0)"),
        LabelLook.RouteWaypoint =>
            new(11, 600, 11, 600, NameLineHeight, 6, 2, 0, 4, "var(--map-bearing, #06b6d4)", "var(--map-on-bearing, #0f172a)", "transparent")
            { FillOpacity = 0.92 },
        LabelLook.EditNumber => new(11, 700, 11, 700, 1, 1, 0, 0, 0, "transparent", "var(--map-on-edit, #0f172a)", "transparent"),
        LabelLook.Drift =>
            OnMap(MapNamePx(big), 600, "var(--map-current-ink, #6d28d9)", "var(--map-current-halo, rgba(255, 255, 255, 0.85))"),
        _ => throw new ArgumentOutOfRangeException(nameof(look), look, "a label look without a style"),
    };

    private static LabelLookStyle Name(string fill, string text, bool big) => big
        ? new(14, 400, 14, 400, BigNameLineHeight, 7, 3, 0, 4, fill, text, "transparent")
        : new(11, 400, 11, 400, NameLineHeight, 6, 2, 0, 4, fill, text, "transparent");

    private static LabelLookStyle Chip(string fill, string text, string border, bool big) => big
        ? new(14, 500, 15.5, 700, ChipLineHeight, 10, 5, 1, 4, fill, text, border)
        : new(11, 500, 11.5, 700, ChipLineHeight, 8, 3, 1, 4, fill, text, border);

    // No box: ringed in the lines' casing where the theme has one. The halo's
    // room is the clear edge that gives the look's empty pill (a pending
    // label) a size.
    private static LabelLookStyle RingLabel(double px, int weight, double lineHeight, double paddingX, string ink) =>
        new(px, weight, px, weight, lineHeight, paddingX, 0, 0, 0, "transparent", ink, "transparent")
        { HaloPx = 1.5, Halo = "var(--map-casing, transparent)" };

    private static LabelLookStyle MeasurePanel(string fill, string text, string border) =>
        new(11.5, 500, 11.5, 500, 1.3, 10, 4, 1, 6, fill, text, border);

    private static LabelLookStyle RouteLegPanel(string fill, string text, string border) =>
        new(10.5, 500, 10.5, 500, 1.2, 6, 1, 1, 4, fill, text, border);

    private static LabelLookStyle City(string ink, string halo, bool big) => OnMap(big ? 16 : 13, 600, ink, halo);

    private static LabelLookStyle PlaceName(string ink, string halo, bool big) => OnMap(MapNamePx(big), 500, ink, halo);

    private static LabelLookStyle WaterName(string ink, string halo, bool big) =>
        OnMap(MapNamePx(big), 400, ink, halo) with { Italic = true };

    private static double MapNamePx(bool big) => big ? 13.5 : 11;

    private static LabelLookStyle OnMap(double px, int weight, string ink, string halo) =>
        new(px, weight, px, weight, 1.2, 1, 0, 0, 0, "transparent", ink, "transparent") { HaloPx = 1.5, Halo = halo };

    /// <summary>The default (dark) theme: a dark pill, light ink.</summary>
    public static LabelLooks Dark { get; } = new(look => DarkStyle(look, big: false));

    /// <summary><c>.theme-effective-light</c>: a white pill, slate ink, and
    /// the darker red and amber ink that passes AA on white.</summary>
    public static LabelLooks Light { get; } = new(look => LightStyle(look, big: false));

    /// <summary><see cref="Dark"/> under <c>.map-container.big-type</c>.</summary>
    public static LabelLooks DarkBigType { get; } = new(look => DarkStyle(look, big: true));

    /// <summary><see cref="Light"/> under <c>.map-container.big-type</c>.</summary>
    public static LabelLooks LightBigType { get; } = new(look => LightStyle(look, big: true));

    /// <summary><c>.theme-high-contrast</c>: white boxes, black ink.</summary>
    public static LabelLooks HighContrast { get; } = new(look => HighContrastStyle(look, big: false));

    /// <summary><see cref="HighContrast"/> under <c>.map-container.big-type</c>.</summary>
    public static LabelLooks HighContrastBigType { get; } = new(look => HighContrastStyle(look, big: true));

    /// <summary>The looks for a theme and type size. Night takes the dark ones,
    /// whose colour tokens it redefines.</summary>
    public static LabelLooks For(ChartThemeKind kind, bool bigType) => kind switch
    {
        ChartThemeKind.Light => bigType ? LightBigType : Light,
        ChartThemeKind.HighContrast => bigType ? HighContrastBigType : HighContrast,
        ChartThemeKind.Dark or ChartThemeKind.Night => bigType ? DarkBigType : Dark,
    };

    public string FontFamily { get; } = MapFontFamily;

    /// <exception cref="ArgumentOutOfRangeException">An undefined look.</exception>
    public LabelLookStyle Of(LabelLook look) => (uint)look < Count
        ? _styles[(int)look]
        : throw new ArgumentOutOfRangeException(nameof(look), look, "unknown label look");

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
