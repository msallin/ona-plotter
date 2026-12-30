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

    // The chips of the radar's HUD card and of its row in the Layers panel.
    private static IEnumerable<(string, string?, string, double)> RadarChips(string surface) =>
        new[] { "standby", "transmit", "warming", "preparing", "off", "nodata", "nohdg" }
            .Select(state => ($".radar-status-{state}", (string?)$".radar-status-{state}", surface, Text));

    private static readonly (string Ink, string? Fill, string Surface, double Minimum)[] Pairs =
    [
        (".ap-mode-btn.active", ".ap-mode-btn.active", "--hud-card-bg", Text),
        // No surface of its own on the wide stack: it lies on the chart, whose palest ground is white.
        (".alarm-overflow", ".alarm-overflow", "#ffffff", Text),
        (".ctrl-more-item.ctrl-more-active", ".ctrl-more-item.ctrl-more-active", "--panel-bg-strong", Text),
        (".ctrl-more-ico", ".ctrl-more-item.ctrl-more-active", "--panel-bg-strong", Graphic),
        (".chart-rendering-dot", null, "--panel-bg", Graphic),
        (".polar-plot-legend", null, "--sk-surface", Text),
        (".hud-unit", null, "--hud-card-bg", Text),
        (".hud-label", null, "--hud-card-bg", Text),
        (".hud-threshold", null, "--hud-card-bg", Text),
        (".hud-position", null, "--hud-card-bg", Text),
        (".hud-stale-badge", ".hud-stale-badge", "--hud-card-bg", Text),
        (".hud-dead-badge", ".hud-dead-badge", "--hud-card-bg", Text),
        (".confirm-btn-primary", ".confirm-btn-primary", "--sk-surface", Text),
        (".confirm-btn-danger", ".confirm-btn-danger", "--sk-surface", Text),
        (".resource-delete-btn.confirming", ".resource-delete-btn.confirming", "--panel-bg-strong", Text),
        (".btn-primary", ".btn-primary", "--sk-surface", Text),
        (".btn-outline-danger:hover", ".btn-outline-danger:hover", "--sk-surface", Text),
        (".update-available-chip", ".update-available-chip", "--sk-top-row-bg", Text),
        (".connection-status.stale", ".connection-status.stale", "--sk-top-row-bg", Text),
        (".connection-status.disconnected", ".connection-status.disconnected", "--sk-top-row-bg", Text),
        (".chart-quick-chip", ".chart-quick-chip", "--map-empty", Text),
        (".chart-quick-chip.active", ".chart-quick-chip.active", "--map-empty", Text),
        (".ctrl-btn", null, "--ctrl-bg", Text),
        (".ctrl-btn.active", ".ctrl-btn.active", "--ctrl-bg", Text),
        (".map-btn", ".map-btn", "--panel-bg-strong", Text),
        (".map-btn.active", ".map-btn.active", "--panel-bg-strong", Text),
        (".route-wp-tooltip", ".route-wp-tooltip", "--map-empty", Text),
        (".route-action-danger", ".route-action-danger", "--panel-bg-strong", Text),
        (".region-popup-hazard", ".region-popup-hazard", "--panel-bg-strong", Text),
        (".route-edit-wp-remove:hover", ".route-edit-wp-remove:hover", "--panel-bg-strong", Text),
        (".anchor-edit-sub.anchor-edit-moving", null, "--panel-bg-strong", Text),
        (".mob-popup-share-btn", null, "--panel-bg-strong", Text),
        (".ctx-menu-danger", null, "--panel-bg-strong", Text),
        (".btn-outline-danger", null, "--sk-surface", Text),
        (".rawstream-source", null, "--sk-surface", Text),
        .. RadarChips("--hud-card-bg"), .. RadarChips("--panel-bg"),
    ];

    // In the order the cascade applies them: a more specific block comes later.
    private static Dictionary<string, string> Tokens(string look) => AppCss.Declarations(look switch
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
    private static string? Value(string look, string selector, string property)
    {
        string night = ".night-mode-global " + selector;
        return AppCss.Declarations(look == "night" && AppCss.Rules.Any(r => r.Selector == night) ? [selector, night] : [selector])
            .GetValueOrDefault(property);
    }

    private static string Fill(string look, string selector) =>
        Value(look, selector, "background") ?? Value(look, selector, "background-color")!;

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
                ground = Over(Color(tokens, Fill(look, fillRule)), 1, ground);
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
