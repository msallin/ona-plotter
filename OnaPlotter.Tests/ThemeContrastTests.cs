using System.Globalization;
using System.Text.RegularExpressions;
using OnaPlotter.Engine.Render;
using static OnaPlotter.Tests.ColorMath;

namespace OnaPlotter.Tests;

/// <summary>
/// Text and marks of <c>app.css</c> against the fill and surface they lie on,
/// in the four looks the app has: the dark theme, the light one, high contrast
/// and night. Each row takes its colours from the rules themselves, so a
/// literal that only suits the dark theme fails in the others.
/// </summary>
public class ThemeContrastTests
{
    // WCAG's limits for text and for a graphic.
    private const double Text = 4.5;
    private const double Graphic = 3;
    // A severity ink on its own tint, the fill every warning chip has: just under text.
    private const double Chip = 4;

    // The chips of the radar's HUD card and of its row in the Layers panel.
    private static IEnumerable<(string, string?, string, double)> RadarChips(string surface) =>
        new[] { "standby", "transmit", "warming", "preparing", "off", "nodata", "nohdg" }
            .Select(state => ($".radar-status-{state}", (string?)$".radar-status-{state}", surface, Chip));

    private static readonly (string Ink, string? Fill, string Surface, double Minimum)[] Pairs =
    [
        (".ap-mode-btn.active", ".ap-mode-btn.active", "--hud-card-bg", Text),
        // No surface of its own on the wide stack: it lies on the chart, whose palest ground is white.
        (".alarm-overflow", ".alarm-overflow", "#ffffff", Text),
        (".ctrl-more-item.ctrl-more-active", ".ctrl-more-item.ctrl-more-active", "--panel-bg-strong", Text),
        (".ctrl-more-ico", ".ctrl-more-item.ctrl-more-active", "--panel-bg-strong", Graphic),
        (".chart-rendering-dot", null, "--panel-bg", Graphic),
        (".polar-plot-legend", null, "--sk-surface", Text),
        .. RadarChips("--hud-card-bg"), .. RadarChips("--panel-bg"),
    ];

    // The rules outside every at-rule: each selector of a list with its body.
    private static readonly (string Selector, string Body)[] Rules = TopLevelRules(Regex.Replace(
        RepoFiles.Read("OnaPlotter", "wwwroot", "css", "app.css"), @"/\*.*?\*/", "", RegexOptions.Singleline));

    private static (string, string)[] TopLevelRules(string css)
    {
        var rules = new List<(string, string)>();
        int depth = 0, start = 0, open = 0;
        for (int i = 0; i < css.Length; i++)
        {
            if (css[i] == '{' && depth++ == 0) open = i;
            else if (css[i] == '}' && --depth == 0)
            {
                string head = css[start..open].Trim();
                if (!head.StartsWith('@'))
                    rules.AddRange(head.Split(',').Select(s => (s.Trim(), css[(open + 1)..i])));
                start = i + 1;
            }
            else if (css[i] == ';' && depth == 0) start = i + 1;
        }
        return [.. rules];
    }

    private static Dictionary<string, string> Declarations(params string[] selectors)
    {
        var declarations = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string selector in selectors)
        foreach (var (_, body) in Rules.Where(r => r.Selector == selector))
        foreach (Match d in Regex.Matches(body, @"(?<![\w-])([\w-]+)\s*:\s*([^;]+?)\s*(?:;|$)"))
            declarations[d.Groups[1].Value] = d.Groups[2].Value;
        return declarations;
    }

    // In the order the cascade applies them: a more specific block comes later.
    private static Dictionary<string, string> Tokens(string look) => Declarations(look switch
    {
        "dark" => [":root"],
        "light" => [":root", ":root.theme-effective-light", ":root.theme-light",
            ":root.theme-effective-light:not(.night-mode-global)"],
        "high-contrast" => [":root", ":root.theme-effective-light", ":root.theme-high-contrast",
            ":root.theme-effective-light:not(.night-mode-global)", ":root.theme-high-contrast:not(.night-mode-global)"],
        _ => [":root", ".night-mode-global"],
    });

    private static Rgba Color(Dictionary<string, string> tokens, string value)
    {
        while (value.Contains("var(", StringComparison.Ordinal))
            value = Regex.Replace(value, @"var\((--[\w-]+)\)", m => tokens[m.Groups[1].Value]);
        return Css(value);
    }

    /// <summary>A declaration of a rule as the look has it, night's own rule
    /// for the selector over the base one.</summary>
    private static string? Value(string look, string selector, string property) =>
        Declarations(look == "night" ? [selector, ".night-mode-global " + selector] : [selector])
            .GetValueOrDefault(property);

    [Test]
    [Arguments("dark")]
    [Arguments("light")]
    [Arguments("high-contrast")]
    [Arguments("night")]
    public async Task Every_Ink_Can_Be_Read_On_Its_Fill(string look)
    {
        var tokens = Tokens(look);
        var weak = new List<string>();
        foreach (var (inkRule, fillRule, surface, minimum) in Pairs)
        {
            var ground = Color(tokens, surface.StartsWith('#') ? surface : $"var({surface})");
            if (fillRule is not null)
                ground = Over(Color(tokens, Value(look, fillRule, "background")!), 1, ground);
            var ink = Over(Color(tokens, Value(look, inkRule, "color")!), 1, ground);
            double contrast = Contrast(ink, ground);
            if (contrast < minimum)
                weak.Add(string.Create(CultureInfo.InvariantCulture, $"{inkRule} on {surface}: {contrast:F2}"));
        }

        await Assert.That(weak).IsEmpty();
    }

    // The card's own ink, not a fixed one: the same button stops a transmitting radar.
    [Test]
    public async Task An_Active_Mode_Button_Takes_The_Cards_Ink() =>
        await Assert.That(Value("dark", ".ap-mode-btn.active", "color")).IsEqualTo("var(--hud-ink)");
}
