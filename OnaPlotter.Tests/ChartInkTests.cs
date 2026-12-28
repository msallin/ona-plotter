using System.Globalization;
using System.Text.RegularExpressions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Ais;
using OnaPlotter.Engine.Layers.Anchor;
using OnaPlotter.Engine.Layers.Editing;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Layers.Radar;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Engine.Layers.Routes;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.ColorMath;

namespace OnaPlotter.Tests;

/// <summary>
/// The chart tokens of <c>app.css</c> against the ground they are drawn on:
/// every ink, at each opacity it is drawn at, stands out from every area of the
/// S-57 and base-map palettes of its theme, also with the chart filter turned
/// as far as the base charts take it; in the dark theme lines also show on a
/// pale raster chart, by their casing; and where no chart covers is told from
/// every depth.
/// </summary>
/// <remarks>
/// Dimmed on purpose, to recede, and so not held to these limits: the passed
/// leg and the passed dot, a course that is being stopped, an anchor that is
/// being raised, the waypoint's laylines, a ruler leg to a boat without a fix
/// and a stale own boat.
/// </remarks>
public class ChartInkTests
{
    // Each ink with each opacity a line, label or figure of it is drawn at,
    // and whether that is a line, which has the casing under it.
    private static readonly (string Token, double Opacity, bool Line)[] Inks =
    [
        ("--map-own", OwnShipLines.VectorOpacity, true), ("--map-cog-vector", AisLines.SegmentOpacity, true),
        ("--map-current", OwnShipLines.CurrentOpacity, true), ("--map-current", RouteEditTool.LineOpacity, true),
        ("--map-bearing", OwnShipLines.BearingOpacity, true), ("--map-bearing", OwnShipLines.ArrivalOpacity, true),
        ("--map-bearing", ActiveRoute.PlannedOpacity, true),
        ("--map-anchor-ok", AnchorLook.LineOpacity, true), ("--map-anchor-ok", AnchorLook.TrailOpacity, true),
        ("--map-anchor-ok", OwnShipLines.BoatLaylineOpacity, true),
        ("--sev-warn", AnchorLook.LineOpacity, true), ("--sev-warn", AnchorLook.TrailOpacity, true),
        ("--sev-warn", AisLines.ProjectionOpacity, true), ("--sev-warn", AisLines.SegmentOpacity, true),
        ("--sev-danger", AisLines.ProjectionOpacity, true), ("--sev-danger", AisLines.SegmentOpacity, true),
        ("--map-mob", OwnShipLines.BoatLaylineOpacity, true), ("--map-anchor-drag", AnchorLook.TrailOpacity, true),
        ("--map-danger", 1, false), ("--map-buddy", 1, false), ("--map-radar", 1, false),
        ("--map-radar-ring", RadarRings.InnerOpacity, true), ("--map-radar-ring", RadarRings.ActiveOpacity, true),
        ("--map-radar-ring-label", 1, true), ("--map-radar-ring-label-active", 1, true),
        ("--map-distance-ring", DistanceRings.Opacity, true), ("--map-ais-trail", AisColors.TrailOpacity, true),
        ("--ann-route", SavedRoutes.LineOpacity, true), ("--map-passed", 1, false),
        ("--ann-region", RegionLayer.EdgeOpacity, true), ("--ann-waypoint", 1, false), ("--ann-note", 1, false),
        ("--map-measure", MeasureTool.LineOpacity, true), ("--map-edit", 1, false),
        ("--map-edit", PolygonEditTool.OpenOpacity, true),
        ("--map-stationary", HistoryTrackLayer.StationaryOpacity, true),
        ("--map-stationary", HistoryTrackLayer.DotFillOpacity, true), ("--map-distance-ring-label", 1, true),
        ("--map-speed-slow", OwnTrackLayer.Opacity, true), ("--map-speed-mid", OwnTrackLayer.Opacity, true),
        ("--map-speed-fast", OwnTrackLayer.Opacity, true), ("--map-playback", 1, false), ("--map-accent", 1, false),
        ("--map-trip-2", HistoryTrackLayer.MovingOpacity, true), ("--map-trip-3", HistoryTrackLayer.MovingOpacity, true),
        ("--map-trip-4", HistoryTrackLayer.MovingOpacity, true), ("--map-trip-5", HistoryTrackLayer.MovingOpacity, true),
        ("--map-trip-6", HistoryTrackLayer.MovingOpacity, true), ("--map-trip-7", HistoryTrackLayer.MovingOpacity, true),
        ("--map-trip-8", HistoryTrackLayer.MovingOpacity, true),
    ];

    // The OKLab difference at which two areas are told apart at a glance.
    private const double ToldApart = 7;

    // Land and pale water as raster charts have them.
    private static readonly Rgba[] PaleRaster = [new(0xf2, 0xef, 0xe9, 255), new(0xd4, 0xea, 0xee, 255)];

    private static readonly S57Color[] Depths = [S57Color.Deep, S57Color.Medium, S57Color.Shallow, S57Color.VeryShallow];

    private static readonly string Css = Regex.Replace(
        File.ReadAllText(RepoFiles.PathOf("OnaPlotter", "wwwroot", "css", "app.css")), @"/\*.*?\*/", "", RegexOptions.Singleline);

    /// <summary>A theme's tokens as its canvas computes them, over a chart of
    /// images or not.</summary>
    private static Dictionary<string, string> Tokens(string theme, bool raster = false)
    {
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string block in theme == "dark" ? ["dark"] : new[] { "dark", theme })
        {
            string over = raster ? @"(?:\[data-chart-raster\])?" : "";
            foreach (Match rule in Regex.Matches(Css, $@"\[data-chart-theme=""{block}""\]{over}\s*\{{([^}}]*)\}}"))
            {
                foreach (Match d in Regex.Matches(rule.Groups[1].Value, @"(--[\w-]+)\s*:\s*([^;]+);"))
                    tokens[d.Groups[1].Value] = d.Groups[2].Value.Trim();
            }
        }
        return tokens;
    }

    private static Rgba Color(Dictionary<string, string> tokens, string token)
    {
        string value = tokens[token];
        if (value.StartsWith("var(", StringComparison.Ordinal)) return Color(tokens, value[4..^1]);
        if (value == "transparent") return Rgba.Transparent;
        if (value.StartsWith('#'))
        {
            int rgb = int.Parse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return new Rgba((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);
        }
        var parts = value[(value.IndexOf('(') + 1)..^1].Split(',')
            .Select(p => double.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        return new Rgba((byte)parts[0], (byte)parts[1], (byte)parts[2], (byte)Math.Round(255 * (parts.Length > 3 ? parts[3] : 1)));
    }

    private static ChartThemeKind KindOf(string theme) => theme switch
    {
        "dark" => ChartThemeKind.Dark,
        "light" => ChartThemeKind.Light,
        _ => ChartThemeKind.HighContrast,
    };

    private static (string Name, Rgba Color)[] Grounds(ChartThemeKind kind) => [.. ChartGrounds(kind), .. BaseGrounds(kind)];

    private static (string Name, Rgba Color)[] ChartGrounds(ChartThemeKind kind)
    {
        var chart = S57Style.Chart.PaletteOf(kind);
        return
        [
            .. Depths.Append(S57Color.Drying).Append(S57Color.Land).Append(S57Color.Unsurveyed)
                .Append(S57Color.InlandWater).Append(S57Color.Hazard).Append(S57Color.Structure)
                .Select(c => (c.ToString(), chart[(byte)c])),
        ];
    }

    private static (string Name, Rgba Color)[] BaseGrounds(ChartThemeKind kind)
    {
        var land = OsmBaseStyle.Chart.PaletteOf(kind);
        return
        [
            .. new[] { OsmColor.Land, OsmColor.Water, OsmColor.Ice, OsmColor.Sand, OsmColor.Wetland, OsmColor.BuiltUp }
                .Select(c => ("base " + c, land[(byte)c])),
        ];
    }

    [Test]
    [Arguments("light")]
    [Arguments("high-contrast")]
    [Arguments("dark")]
    public async Task Every_Ink_Stands_Out_From_Every_Ground(string theme)
    {
        var tokens = Tokens(theme);
        var weak = new List<string>();
        foreach (var (token, opacity, _) in Inks)
        {
            // The radar target's hull has a dark edge of its own.
            if (theme == "dark" && token == "--map-radar") continue;
            foreach (var (name, ground) in Grounds(KindOf(theme)))
            {
                var drawn = Over(Color(tokens, token), opacity, ground);
                double contrast = Contrast(drawn, ground);
                // On a dark chart a hue can tell what brightness does not.
                if (contrast >= 2 || (theme == "dark" && Difference(drawn, ground) >= 13)) continue;
                weak.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{token} at {opacity} on {name}: {contrast:F2}, dE {Difference(drawn, ground):F0}"));
            }
        }

        await Assert.That(weak).IsEmpty();
    }

    // With the sliders turned down a light ground comes down to its dark inks,
    // and turned up it clips; the base charts' limits keep them apart.
    [Test]
    [Arguments("light")]
    [Arguments("high-contrast")]
    public async Task Every_Ink_Stands_Out_Wherever_The_Sliders_Are(string theme)
    {
        var tokens = Tokens(theme);
        var kind = KindOf(theme);
        var weak = new HashSet<string>();
        var chain = new ColorChain();
        foreach (var (depths, grounds) in new[] { (true, ChartGrounds(kind)), (false, BaseGrounds(kind)) })
        {
            var limits = ChartFilterLimits.For(kind, depths, palettes: true);
            for (int contrast = limits.MinContrast; contrast <= limits.MaxContrast; contrast += 5)
            for (int brightness = limits.MinBrightness; brightness <= limits.MaxBrightness; brightness += 5)
            for (int saturation = ChartFilter.MinPercent; saturation <= ChartFilter.MaxContrastSaturation; saturation += 25)
            {
                chain.Clear();
                chain.Contrast(contrast / 100.0).Saturate(saturation / 100.0).Brightness(brightness / 100.0);
                foreach (var (name, ground) in grounds)
                {
                    var seen = chain.Apply(ground);
                    foreach (var (token, opacity, _) in Inks)
                    {
                        if (Contrast(Over(Color(tokens, token), opacity, seen), seen) < 1.5)
                            weak.Add($"{token} at {opacity} on {name}");
                    }
                }
            }
        }

        await Assert.That(weak).IsEmpty();
    }

    // The dark theme's inks are bright, and a raster chart can be pale under
    // them: there a line is read by the casing at its sides, a ring's label by
    // its halo and a dot by its edge.
    [Test]
    public async Task Every_Line_Shows_On_A_Pale_Raster_Chart_In_The_Dark_Theme()
    {
        var tokens = Tokens("dark", raster: true);
        var casing = Color(tokens, "--map-casing");
        foreach (var (token, opacity, line) in Inks)
        {
            if (!line) continue;
            var ink = Color(tokens, token);
            foreach (var ground in PaleRaster)
            {
                double shows = Math.Max(Contrast(Over(ink, opacity, ground), ground), Contrast(Over(casing, opacity, ground), ground));
                await Assert.That(shows).IsGreaterThanOrEqualTo(2).Because($"{token} at {opacity} on {ground}");
            }
        }
    }

    [Test]
    [Arguments("light")]
    [Arguments("high-contrast")]
    public async Task A_Light_Chart_Has_No_Casing(string theme) =>
        await Assert.That(Color(Tokens(theme, raster: true), "--map-casing").A).IsEqualTo((byte)0);

    // The rim costs a second pass over every line, and the vector charts' dark
    // areas need none.
    [Test]
    public async Task The_Dark_Chart_Has_No_Casing_Without_A_Chart_Of_Images() =>
        await Assert.That(Color(Tokens("dark"), "--map-casing").A).IsEqualTo((byte)0);

    [Test]
    public async Task The_Renderer_Cases_The_Lines_From_The_Regions_Up()
    {
        string js = File.ReadAllText(RepoFiles.PathOf("OnaPlotter", "wwwroot", "js", "gl", "glDraw.js"));
        await Assert.That(js).Contains($"export const FIRST_CASED_SLOT = {(int)SceneSlot.Regions};");
    }

    // The alarm lines have their colour alone to be seen by.
    [Test]
    [Arguments("light")]
    [Arguments("high-contrast")]
    [Arguments("dark")]
    public async Task The_Danger_Ink_Is_Told_From_Every_Ground_Without_Red_Or_Green(string theme)
    {
        var danger = Color(Tokens(theme), "--sev-danger");
        var weak = new List<string>();
        foreach (var (name, ground) in Grounds(KindOf(theme)))
        {
            var drawn = Over(danger, AisLines.ProjectionOpacity, ground);
            foreach (var eyes in new[] { Dichromacy.Protanopia, Dichromacy.Deuteranopia })
            {
                double apart = Difference(Seen(drawn, eyes), Seen(ground, eyes));
                if (apart < ToldApart) weak.Add($"{name}, {eyes}: dE {apart:F0}");
            }
        }

        await Assert.That(weak).IsEmpty();
    }

    [Test]
    [Arguments("light")]
    [Arguments("high-contrast")]
    [Arguments("dark")]
    public async Task Wind_And_Current_Figures_Have_An_Ink_Or_A_Halo_That_Stands_Out(string theme)
    {
        var tokens = Tokens(theme);
        foreach (string figure in new[] { "--map-wind", "--map-current-ink" })
        {
            string halo = figure == "--map-wind" ? "--map-wind-halo" : "--map-current-halo";
            foreach (var (name, ground) in Grounds(KindOf(theme)))
            {
                double ink = Contrast(Color(tokens, figure), ground);
                // The ink against its halo over the ground.
                double onHalo = Contrast(Color(tokens, figure), Over(Color(tokens, halo), 1, ground));
                await Assert.That(Math.Max(ink, onHalo)).IsGreaterThanOrEqualTo(3).Because($"{figure} on {name}");
            }
        }
    }

    [Test]
    [Arguments("light")]
    [Arguments("high-contrast")]
    [Arguments("dark")]
    public async Task Where_No_Chart_Covers_Is_Told_From_Every_Depth(string theme)
    {
        var empty = Color(Tokens(theme), "--map-empty");
        var chart = S57Style.Chart.PaletteOf(KindOf(theme));
        foreach (var depth in Depths)
            await Assert.That(Difference(empty, chart[(byte)depth])).IsGreaterThanOrEqualTo(ToldApart).Because(depth.ToString());
    }

    [Test]
    [Arguments("light", 0.45)]
    [Arguments("high-contrast", 0.3)]
    public async Task A_Vessels_Vector_Stands_Out_On_A_Light_Chart(string theme, double scale)
    {
        Rgba[] ships =
        [
            AisPalette.Cargo, AisPalette.Tanker, AisPalette.Passenger, AisPalette.Fishing, AisPalette.Sailing,
            AisPalette.Pleasure, AisPalette.Tug, AisPalette.Military, AisPalette.Sar, AisPalette.Default,
        ];
        foreach (var ship in ships)
        {
            var scaled = AisColors.Scaled(ship, scale);
            foreach (var (name, ground) in Grounds(KindOf(theme)))
                await Assert.That(Contrast(scaled, ground)).IsGreaterThanOrEqualTo(2).Because($"{ship} on {name}");
        }
    }
}
