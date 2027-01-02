using System.Globalization;
using System.Text.RegularExpressions;
using OnaPlotter.Engine.Map.Labels;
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
        (".region-popup-hazard", ".region-popup-hazard", "--panel-bg-strong", Text),
        (".anchor-edit-sub.anchor-edit-moving", null, "--panel-bg-strong", Text),
        (".ctx-menu-danger", null, "--panel-bg-strong", Text),
        (".rawstream-source", null, "--sk-surface", Text),
        (".rawstream-context", null, "--sk-surface", Text),
        (".alarm-readiness-blocked", null, "--sk-surface", Text),
        ("a", null, "--sk-bg", Text),
        ("a", null, "--sk-surface", Text),
        (".ona-popup-host a", null, "--panel-bg-strong", Text),
        (".paths-plugin code", null, "--sk-surface", Text),
        // The accent as text.
        (".forecast-bar-later .forecast-bar-time", null, "--hud-card-bg", Text),
        (".forecast-bar-btn.active", ".forecast-bar-btn", "--hud-card-bg", Text),
        (".shortcuts-grid kbd", ".shortcuts-grid kbd", "--panel-bg-strong", Text),
        (".wind-polar-key-link", null, "--sk-surface", Text),
        (".hud-card-progress", null, "--hud-card-bg", Text),
        (".ctrl-btn.active .ctrl-ico", ".ctrl-btn.active", "--ctrl-bg", Graphic),
        (".paths-row.paths-row-missing > *", null, "--sk-surface", Text),
        (".section-count", null, "--panel-bg", Text),
        (".build-stamp-time", null, "--sk-bg", Text),
        (".route-edit-wp-badge", ".route-edit-wp-badge", "--panel-bg-strong", Text),
        // Chips and the credit lie on the chart, whose palest ground is white.
        (".snooze-chip", ".snooze-chip", "#ffffff", Text),
        (".snooze-chip-time", ".snooze-chip", "#ffffff", Text),
        (".harbor-chip", ".harbor-chip", "#ffffff", Text),
        (".ona-map-attribution", ".ona-map-attribution", "#ffffff", Text),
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

    // A banner's buttons lie on its fill with its ink; Mute and Snooze have a
    // fill of their own, which must not move towards that ink.
    [Test]
    [Arguments("dark")]
    [Arguments("light")]
    [Arguments("high-contrast")]
    [Arguments("night")]
    public async Task A_Warning_Banners_Buttons_Can_Be_Read_At_Rest_And_Hovered(string look)
    {
        var tokens = Tokens(look);
        foreach (var (name, value) in AppCss.Declarations(".alarm-banner-warn"))
            if (name.StartsWith("--", StringComparison.Ordinal))
                tokens[name] = value;
        var banner = Color(tokens, "var(--alarm-warn-bg)");
        var weak = new List<string>();
        foreach (string fill in new[] { "--alarm-action-bg", "--alarm-action-hover-bg" })
        {
            var ground = Over(Color(tokens, $"var({fill})"), 1, banner);
            double contrast = Contrast(Over(Color(tokens, "var(--alarm-warn-fg)"), 1, ground), ground);
            if (contrast < Text)
                weak.Add(string.Create(CultureInfo.InvariantCulture, $"{fill}: {contrast:F2}"));
        }

        await Assert.That(weak).IsEmpty();
    }

    // A kind of .map-btn sets the --btn-* tokens on the button itself, so its
    // custom properties lie over the look's.
    [Test]
    [Arguments("dark")]
    [Arguments("light")]
    [Arguments("high-contrast")]
    [Arguments("night")]
    public async Task Every_Kind_Of_Button_Can_Be_Read_At_Rest_And_Hovered(string look)
    {
        string[][] kinds =
        [
            [".map-btn-main"], [".map-btn-danger"], [".map-btn-quiet"],
            [".map-btn-main", ".map-btn-danger", ".map-btn-main.map-btn-danger"],
        ];
        var weak = new List<string>();
        foreach (string[] kind in kinds)
        {
            var tokens = Tokens(look);
            foreach (var (name, value) in AppCss.Declarations(kind))
                if (name.StartsWith("--", StringComparison.Ordinal))
                    tokens[name] = value;
            foreach (string surface in new[] { "--panel-bg-strong", "--sk-surface", "--route-popup-bg" })
            foreach (var (state, ink, fill) in new[] { ("rest", "--btn-ink", "--btn-bg"), ("hovered", "--btn-hover-ink", "--btn-hover-bg") })
            {
                var ground = Color(tokens, $"var({surface})");
                ground = tokens[fill] == "transparent" ? ground : Over(Color(tokens, tokens[fill]), 1, ground);
                double contrast = Contrast(Over(Color(tokens, tokens[ink]), 1, ground), ground);
                if (contrast < Text)
                    weak.Add(string.Create(CultureInfo.InvariantCulture, $"{kind[^1]} {state} on {surface}: {contrast:F2}"));
            }
        }

        await Assert.That(weak).IsEmpty();
    }

    // On a phone the top bar's Notifications button is tinted while an alarm
    // stands. The rule is under a size query, which AppCss.Rules leaves out.
    [Test]
    [Arguments("dark")]
    [Arguments("light")]
    [Arguments("high-contrast")]
    [Arguments("night")]
    public async Task The_Tinted_Notifications_Button_Can_Be_Read(string look)
    {
        var tokens = Tokens(look);
        string rule = Regex.Match(AppCss.Text, @"\.alarm-log-btn\.alarm-log-btn-active\s*\{([^}]*)\}").Groups[1].Value;
        string tint = Regex.Match(rule, @"--btn-bg:\s*([^;]+);").Groups[1].Value;
        var row = Color(tokens, "var(--sk-top-row-bg)");
        var ground = Over(Color(tokens, tint), 1, row);

        await Assert.That(Contrast(Over(Color(tokens, tokens["--btn-ink"]), 1, ground), ground)).IsGreaterThanOrEqualTo(Text);
    }

    // Night vision: the main action is the loudest of an editor's buttons, and
    // no louder than it takes. The answer that destroys stays louder still.
    [Test]
    public async Task At_Night_The_Main_Action_Is_Dim_And_The_Destroying_Answer_Stands_Above_It()
    {
        double Loudness(params string[] kind)
        {
            var tokens = Tokens("night");
            foreach (var (name, value) in AppCss.Declarations(kind))
                if (name.StartsWith("--", StringComparison.Ordinal))
                    tokens[name] = value;
            var panel = Color(tokens, "var(--panel-bg-strong)");
            return Contrast(Over(Color(tokens, tokens["--btn-bg"]), 1, panel), panel);
        }
        double normal = Loudness(".map-btn");
        double main = Loudness(".map-btn-main");
        double destroying = Loudness(".map-btn-main", ".map-btn-danger", ".map-btn-main.map-btn-danger");

        await Assert.That(main).IsGreaterThan(normal * 1.4);
        await Assert.That(main).IsLessThan(2.5);
        await Assert.That(destroying).IsGreaterThan(main * 2);
    }

    // The points of a route under edit: numbered dots on the chart, beside the
    // edit's own line (--map-current).
    [Test]
    [Arguments("dark")]
    [Arguments("light")]
    [Arguments("high-contrast")]
    [Arguments("night")]
    public async Task A_Route_Points_Handle_Carries_Its_Number(string look)
    {
        var tokens = Tokens(look);
        var handle = Color(tokens, "var(--map-edit)");

        await Assert.That(Contrast(Color(tokens, "var(--map-on-edit)"), handle)).IsGreaterThanOrEqualTo(Text);
        await Assert.That(Contrast(handle, Color(tokens, "var(--map-empty)"))).IsGreaterThanOrEqualTo(Graphic);
    }

    // Red light only, and no light ring: a point is not to dazzle, nor to be
    // taken for the line it lies on.
    [Test]
    public async Task A_Route_Points_Handle_Is_Dim_And_Red_At_Night()
    {
        var tokens = Tokens("night");
        var handle = Color(tokens, "var(--map-edit)");
        var ring = Color(tokens, "var(--map-edit-ring)");
        var line = Color(tokens, "var(--map-current)");

        await Assert.That(handle.R > 2 * handle.B).IsTrue();
        await Assert.That(Contrast(line, handle)).IsGreaterThanOrEqualTo(2);
        await Assert.That(Contrast(ring, handle)).IsLessThan(3);
    }

    // The boxes the chart writes names, measurements and legs into. Night takes
    // the dark looks, so their colours are the tokens'.
    [Test]
    [Arguments(LabelLook.Name)]
    [Arguments(LabelLook.Vector)]
    [Arguments(LabelLook.Measure)]
    [Arguments(LabelLook.RouteLeg)]
    [Arguments(LabelLook.CpaDanger)]
    [Arguments(LabelLook.CpaWarn)]
    public async Task A_Chart_Labels_Box_Is_Red_And_Readable_At_Night(LabelLook look)
    {
        var tokens = Tokens("night");
        var style = LabelLooks.Dark.Of(look);
        Rgba Resolve(string css) => Regex.Match(css, @"^var\((--[\w-]+),\s*(.+)\)$") is { Success: true } m
            ? Color(tokens, tokens.GetValueOrDefault(m.Groups[1].Value, m.Groups[2].Value))
            : Color(tokens, css);
        var ground = Over(Resolve(style.Fill), style.FillOpacity, Color(tokens, "var(--map-empty)"));

        await Assert.That(ground.R > 2 * ground.B).IsTrue().Because($"ground {ground}");
        await Assert.That(Contrast(Over(Resolve(style.Text), 1, ground), ground)).IsGreaterThanOrEqualTo(Text);
    }

    // An open row of the raw stream is tinted under its context and source.
    [Test]
    [Arguments("dark")]
    [Arguments("light")]
    [Arguments("high-contrast")]
    [Arguments("night")]
    public async Task An_Open_Raw_Row_Can_Be_Read(string look)
    {
        var tokens = Tokens(look);
        var ground = Over(Color(tokens, Fill(look, ".rawstream-entry.expanded")), 1, Color(tokens, "var(--sk-surface)"));
        var weak = new List<string>();
        foreach (string selector in new[] { ".rawstream-context", ".rawstream-source" })
        {
            double opacity = double.Parse(Value(look, selector, "opacity") ?? "1", CultureInfo.InvariantCulture);
            double contrast = Contrast(Over(Color(tokens, Value(look, selector, "color")!), opacity, ground), ground);
            if (contrast < Text)
                weak.Add(string.Create(CultureInfo.InvariantCulture, $"{selector}: {contrast:F2}"));
        }

        await Assert.That(weak).IsEmpty();
    }

    // The card's own ink, not a fixed one: the same button stops a transmitting radar.
    [Test]
    public async Task An_Active_Mode_Button_Takes_The_Cards_Ink() =>
        await Assert.That(Value("dark", ".ap-mode-btn.active", "color")).IsEqualTo("var(--hud-ink)");
}
