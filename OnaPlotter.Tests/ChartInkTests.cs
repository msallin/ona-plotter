using System.Globalization;
using System.Text.RegularExpressions;
using OnaPlotter.Engine.Layers.Ais;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.ColorMath;

namespace OnaPlotter.Tests;

/// <summary>
/// The chart tokens of <c>app.css</c> against the ground they are drawn on:
/// every ink, at its drawn opacity, stands out from every area of the S-57 and
/// base-map palettes of its theme, and where no chart covers is told from
/// every depth.
/// </summary>
public class ChartInkTests
{
    // Each ink with the lowest opacity a line or figure of it is drawn at. A
    // passed point's dot is dimmed on purpose, to recede.
    private static readonly (string Token, double Opacity)[] Inks =
    [
        ("--map-own", 1), ("--map-cog-vector", 0.85), ("--map-current", 0.5), ("--map-bearing", 0.7),
        ("--map-anchor-ok", 0.7), ("--map-mob", 0.85), ("--sev-danger", 0.85), ("--sev-warn", 0.85),
        ("--map-danger", 1), ("--map-buddy", 1), ("--map-radar", 1), ("--map-radar-ring", 0.4),
        ("--map-radar-ring-label", 1), ("--map-distance-ring", 0.5), ("--map-ais-trail", 0.5),
        ("--ann-route", 0.8), ("--map-passed", 1), ("--ann-region", 0.92), ("--ann-waypoint", 1),
        ("--ann-note", 1), ("--map-measure", 0.85), ("--map-edit", 0.8), ("--map-stationary", 0.55),
        ("--map-speed-slow", 0.8), ("--map-speed-mid", 0.8), ("--map-speed-fast", 0.8), ("--map-playback", 1),
        ("--map-accent", 1), ("--map-trip-2", 0.9), ("--map-trip-3", 0.9), ("--map-trip-4", 0.9),
        ("--map-trip-5", 0.9), ("--map-trip-6", 0.9), ("--map-trip-7", 0.9), ("--map-trip-8", 0.9),
    ];

    private static readonly S57Color[] Depths = [S57Color.Deep, S57Color.Medium, S57Color.Shallow, S57Color.VeryShallow];

    private static readonly string Css = Regex.Replace(
        File.ReadAllText(RepoFiles.PathOf("OnaPlotter", "wwwroot", "css", "app.css")), @"/\*.*?\*/", "", RegexOptions.Singleline);

    /// <summary>A theme's tokens as its canvas computes them.</summary>
    private static Dictionary<string, string> Tokens(string theme)
    {
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string block in theme == "dark" ? ["dark"] : new[] { "dark", theme })
        {
            foreach (Match rule in Regex.Matches(Css, $@"\[data-chart-theme=""{block}""\]\s*\{{([^}}]*)\}}"))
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
        if (value.StartsWith('#'))
        {
            int rgb = int.Parse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return new Rgba((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);
        }
        var parts = value[(value.IndexOf('(') + 1)..^1].Split(',')
            .Select(p => double.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        return new Rgba((byte)parts[0], (byte)parts[1], (byte)parts[2], (byte)Math.Round(255 * (parts.Length > 3 ? parts[3] : 1)));
    }

    // High contrast draws its charts in the light palettes.
    private static ChartThemeKind KindOf(string theme) => theme == "dark" ? ChartThemeKind.Dark : ChartThemeKind.Light;

    private static (string Name, Rgba Color)[] Grounds(ChartThemeKind kind)
    {
        var chart = S57Style.Chart.PaletteOf(kind);
        var land = OsmBaseStyle.Chart.PaletteOf(kind);
        return
        [
            .. Depths.Append(S57Color.Drying).Append(S57Color.Land).Append(S57Color.Unsurveyed)
                .Append(S57Color.InlandWater).Append(S57Color.Hazard).Select(c => (c.ToString(), chart[(byte)c])),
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
        foreach (var (token, opacity) in Inks)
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
                    $"{token} on {name}: {contrast:F2}, dE {Difference(drawn, ground):F0}"));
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
            await Assert.That(Difference(empty, chart[(byte)depth])).IsGreaterThanOrEqualTo(7).Because(depth.ToString());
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
