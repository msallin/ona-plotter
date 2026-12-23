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
/// follows the theme as the Leaflet chip does.</para>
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

    /// <summary>The height of the first line in CSS px.</summary>
    public double FirstLinePx => Math.Max(FontPx, TitlePx) * LineHeight;
}

/// <summary>
/// The label looks of one theme, mirroring the Leaflet chart's CSS
/// (<c>app.css</c>) so a label reads the same on either engine:
/// <list type="bullet">
/// <item><see cref="LabelLook.Name"/>: <c>.ais-label</c> over Leaflet's
/// <c>.leaflet-tooltip</c>: 11 px in the map font at Leaflet's line height
/// of 1.5, padding 2 x 6 px, no border, radius 4 px.</item>
/// <item><see cref="LabelLook.CpaDanger"/> and <see cref="LabelLook.CpaWarn"/>:
/// <c>.cpa-label</c>: the title in bold 11.5 px on line 1, the figures at
/// 11 px weight 500 on line 2, line height 1.25, padding 3 x 8 px, a 1 px
/// red (<c>--sev-danger</c>) or amber (<c>--sev-warn</c>) border, radius
/// 4 px.</item>
/// <item><see cref="LabelLook.Vector"/>: <c>.vector-label</c>, the own COG
/// vector's tip label: 10 px weight 500 at the map's line height of 1.5,
/// padding 2 x 6 px, a 1 px faint white border, radius 4 px, a dark fill
/// and light blue ink in every theme and type size (its rules are
/// <c>!important</c> and have no theme or big-type variant).</item>
/// <item><see cref="LabelLook.RadarRing"/> and <see cref="LabelLook.RadarRingActive"/>:
/// <c>.radar-ring-label</c> (10 px weight 500) and its <c>--active</c>
/// variant (11 px bold), line height 1, no box, ink from
/// <c>--map-radar-ring-label</c> and <c>--map-radar-ring-label-active</c>
/// (night mode redefines both); the text halo and the dimmed unit are left
/// out.</item>
/// <item><see cref="LabelLook.RouteWaypoint"/>: <c>.route-wp-tooltip</c>, the
/// active route's next-waypoint label: 11 px weight 600 in white on
/// <c>--map-bearing</c> at 0.92, line height 1.5, padding 2 x 6 px, no
/// border, radius 4 px, in every theme and type size (<c>!important</c>).</item>
/// <item><see cref="LabelLook.EditNumber"/>: the number in
/// <c>.edit-wp-circle</c>: 11 px bold white, no box, in every theme and type
/// size.</item>
/// <item><see cref="LabelLook.Measure"/>: <c>.measure-tooltip</c>: 11.5 px
/// weight 500, line height 1.3, padding 4 x 10 px, a 1 px border, radius
/// 6 px, in every type size.</item>
/// <item><see cref="LabelLook.RouteLeg"/>: <c>.route-edit-leg-tooltip</c>:
/// 10.5 px weight 500, line height 1.2, padding 1 x 6 px, a 1 px border
/// (violet on the dark theme), radius 4 px, in every type size.</item>
/// <item><see cref="LabelLook.RangeRing"/>: <c>.distance-ring-label</c>:
/// 10 px bold ink with no box, slate-300 on the dark theme and slate-600 on
/// the light one, with a 1 px clear edge each side (the box is transparent)
/// so its empty pill has a size. Its text halo (<c>text-shadow</c>) is left
/// out, as the tooltip shadow is.</item>
/// </list>
/// Each comes in the dark and light theme and in big type
/// (<see cref="For"/>). Spaces collapse as in HTML (<c>glAtlas.js</c>).
/// The tooltip's 1-3 px drop shadow is left out: it would fall outside the
/// box the placer reserves, and the boxes are opaque or nearly so.
/// <para>When adding a <see cref="LabelLook"/>: add its style to every table
/// here (<see cref="Of"/> is the exhaustive switch the compiler points at).</para>
/// </summary>
public sealed class LabelLooks
{
    /// <summary>Doubles per look in the table the renderer reads
    /// (<see cref="WriteTable"/>): font px, font weight, title px, title
    /// weight, line height, padding x, padding y, border, radius, then the
    /// fill, text and border colours as <see cref="Rgba.Packed"/> words.</summary>
    public const int Stride = 12;

    /// <summary>Looks in the table, one per <see cref="LabelLook"/> value.</summary>
    public const int Count = LabelLookSet.Count;

    /// <summary>The map font of Leaflet's <c>.leaflet-container</c>.</summary>
    public const string MapFontFamily = "\"Helvetica Neue\", Arial, Helvetica, sans-serif";

    // Leaflet's tooltip line height (.leaflet-container) and the chip's.
    private const double NameLineHeight = 1.5;
    private const double ChipLineHeight = 1.25;

    // .map-container.big-type: the pill at 14 px, line height 1.15, padding
    // 3 x 7; the chip at 14 px with a 15.5 px title, padding 5 x 10.
    private const double BigNameLineHeight = 1.15;

    private static LabelLookStyle Name(string fill, string text, bool big) => big
        ? new(14, 400, 14, 400, BigNameLineHeight, 7, 3, 0, 4, fill, text, "transparent")
        : new(11, 400, 11, 400, NameLineHeight, 6, 2, 0, 4, fill, text, "transparent");

    private static LabelLookStyle Chip(string fill, string text, string border, bool big) => big
        ? new(14, 500, 15.5, 700, ChipLineHeight, 10, 5, 1, 4, fill, text, border)
        : new(11, 500, 11.5, 700, ChipLineHeight, 8, 3, 1, 4, fill, text, border);

    private static readonly LabelLookStyle VectorPill =
        new(10, 500, 10, 500, NameLineHeight, 6, 2, 1, 4, "rgba(30, 34, 44, 0.85)", "#93c5fd", "rgba(255, 255, 255, 0.08)");

    // A 1 px clear edge on each side, which the transparent box never shows,
    // gives the look's empty pill (a pending label) a size.
    private static LabelLookStyle Ring(string text) =>
        new(10, 600, 10, 600, NameLineHeight, 1, 0, 0, 0, "transparent", text, "transparent");

    // .radar-ring-label: line height 1, no box, the same clear edge; the
    // active ring's label heavier. Ink from the theme's (and night mode's)
    // tokens. Left out, as for the distance rings: the text halo and the
    // dimmed " nm" unit span.
    private static readonly LabelLookStyle RadarRingLabel =
        new(10, 500, 10, 500, 1, 1, 0, 0, 0, "transparent", "var(--map-radar-ring-label, #94a3b8)", "transparent");

    private static readonly LabelLookStyle RadarRingActiveLabel =
        new(11, 700, 11, 700, 1, 1, 0, 0, 0, "transparent", "var(--map-radar-ring-label-active, #e2e8f0)", "transparent");

    // .route-wp-tooltip: !important throughout, so one style for every theme
    // and type size; its fill follows the token.
    private static readonly LabelLookStyle RouteWaypointLabel =
        new(11, 600, 11, 600, NameLineHeight, 6, 2, 0, 4, "var(--map-bearing, #06b6d4)", "#ffffff", "transparent") { FillOpacity = 0.92 };

    private static readonly LabelLookStyle EditNumberLabel =
        new(11, 700, 11, 700, 1, 1, 0, 0, 0, "transparent", "#ffffff", "transparent");

    private static LabelLookStyle MeasurePanel(string fill, string text, string border) =>
        new(11.5, 500, 11.5, 500, 1.3, 10, 4, 1, 6, fill, text, border);

    private static LabelLookStyle RouteLegPanel(string fill, string text, string border) =>
        new(10.5, 500, 10.5, 500, 1.2, 6, 1, 1, 4, fill, text, border);

    private static LabelLooks DarkOf(bool big) => new(MapFontFamily,
        Name("rgb(15, 18, 25)", "#cbd5e1", big),
        Chip("rgba(10, 12, 18, 0.88)", "#fecaca", "var(--sev-danger, #ef4444)", big),
        Chip("rgba(10, 12, 18, 0.88)", "#fde68a", "var(--sev-warn, #f59e0b)", big),
        VectorPill,
        Ring("#cbd5e1"),
        RadarRingLabel,
        RadarRingActiveLabel,
        RouteWaypointLabel,
        EditNumberLabel,
        MeasurePanel("rgba(30, 34, 44, 0.92)", "var(--sk-text, #e2e8f0)", "rgba(255, 255, 255, 0.12)"),
        RouteLegPanel("rgba(15, 17, 22, 0.82)", "var(--sk-text, #e2e8f0)", "rgba(167, 139, 250, 0.35)"));

    private static LabelLooks LightOf(bool big) => new(MapFontFamily,
        Name("#ffffff", "#1e293b", big),
        Chip("rgba(255, 255, 255, 0.92)", "#991b1b", "var(--sev-danger, #b91c1c)", big),
        Chip("rgba(255, 255, 255, 0.92)", "#92400e", "var(--sev-warn, #b45309)", big),
        VectorPill,
        Ring("#475569"),
        RadarRingLabel,
        RadarRingActiveLabel,
        RouteWaypointLabel,
        EditNumberLabel,
        MeasurePanel("rgba(255, 255, 255, 0.96)", "var(--sk-text, #0f172a)", "var(--sk-border, #94a3b8)"),
        RouteLegPanel("rgba(255, 255, 255, 0.92)", "var(--sk-text, #0f172a)", "var(--sk-border, #94a3b8)"));

    /// <summary>The default (dark) theme: a dark pill, light ink.</summary>
    public static LabelLooks Dark { get; } = DarkOf(big: false);

    /// <summary><c>.theme-effective-light</c>: a white pill, slate ink, and
    /// the darker red and amber ink that passes AA on white.</summary>
    public static LabelLooks Light { get; } = LightOf(big: false);

    /// <summary><see cref="Dark"/> under <c>.map-container.big-type</c>.</summary>
    public static LabelLooks DarkBigType { get; } = DarkOf(big: true);

    /// <summary><see cref="Light"/> under <c>.map-container.big-type</c>.</summary>
    public static LabelLooks LightBigType { get; } = LightOf(big: true);

    /// <summary>The looks for a theme and type size, the ones the Leaflet
    /// chart's CSS gives its labels in that state.</summary>
    public static LabelLooks For(bool light, bool bigType) =>
        light ? (bigType ? LightBigType : Light) : (bigType ? DarkBigType : Dark);

    public LabelLooks(string fontFamily, LabelLookStyle name, LabelLookStyle cpaDanger, LabelLookStyle cpaWarn,
        LabelLookStyle vector, LabelLookStyle rangeRing, LabelLookStyle radarRing, LabelLookStyle radarRingActive,
        LabelLookStyle routeWaypoint, LabelLookStyle editNumber, LabelLookStyle measure, LabelLookStyle routeLeg)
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
        _ => throw new ArgumentOutOfRangeException(nameof(look), look, "unknown label look"),
    };

    /// <summary>
    /// Conservative metrics of <paramref name="look"/> for the placer's
    /// estimate of a text not measured yet: the first line's height, a
    /// widest advance of 1.25 em of the larger font (wider than any Latin,
    /// Greek or Cyrillic glyph and than a full-width one; a rare wider glyph,
    /// such as U+FDFD, makes the estimate short until the text is measured,
    /// which is that same frame), and the padding
    /// with the border plus 1 px, which covers the rounding of the box up to
    /// whole device pixels at any ratio of 0.5 and above.
    /// </summary>
    public LabelLookMetrics MetricsOf(LabelLook look)
    {
        var s = Of(look);
        double em = Math.Max(s.FontPx, s.TitlePx);
        return new LabelLookMetrics((float)s.FirstLinePx, (float)(1.25 * em),
            (float)(s.PaddingXPx + s.BorderPx + 1), (float)(s.PaddingYPx + s.BorderPx + 1));
    }

    /// <summary>Writes the renderer's look table (<see cref="Stride"/>
    /// doubles per look, in <see cref="LabelLook"/> order) into
    /// <paramref name="table"/>, colours resolved against the live theme.</summary>
    public void WriteTable(Span<double> table, IGlBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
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
            d[9] = Rgba.FromPacked(bridge.ResolveColor(s.Fill)).WithOpacity(s.FillOpacity).Packed;
            d[10] = bridge.ResolveColor(s.Text);
            d[11] = bridge.ResolveColor(s.Border);
        }
    }
}
