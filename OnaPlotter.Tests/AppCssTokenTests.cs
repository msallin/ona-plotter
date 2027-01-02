using System.Drawing;
using System.Text.RegularExpressions;

namespace OnaPlotter.Tests;

/// <summary>
/// Static checks over <c>wwwroot/css/app.css</c> (and the scoped
/// <c>*.razor.css</c> / inline Razor styles) that keep the design-token
/// system honest:
/// <list type="bullet">
/// <item>every <c>var(--token)</c> resolves to a token the stylesheet
///   defines, so nothing silently falls back to a hardcoded colour that
///   skips night mode and the light themes;</item>
/// <item>night mode redefines every token the light theme redefines, so
///   no light-or-dark-only value leaks white or blue chrome into the
///   red-shifted palette;</item>
/// <item>the light token block applies to the System theme only when the
///   OS is light (via <c>.theme-effective-light</c>), so System on a dark
///   OS keeps the full dark palette.</item>
/// </list>
/// </summary>
public class AppCssTokenTests
{
    // Tokens defined outside app.css: Bootstrap's --bs-* palette, the bottom HUD
    // stack and route-edit bar sizes hudLayout.js publishes there
    // (--bc-stack-h, --br-stack-h, the corner widths --br-stack-w /
    // --bl-stack-w / --tl-stack-w, --edit-bar-h, --safety-strip-h) and the
    // Layers button offset it publishes there (--layers-btn-right), the alarm banner
    // height alarmBannerLayout.js publishes on the document root
    // (--alarm-banner-h), and the context-menu room ContextMenuPlacement
    // writes inline (--ctx-room), and the popup tip's x glPopup.js writes
    // on each GL popup (--ona-popup-tip-x), and the hold time the elements
    // held to confirm carry inline (HoldToConfirm.Style).
    private static readonly Regex ExternallyDefined = new(
        @"^--(bs-|b[cr]-stack-h$|(br|bl|tl)-stack-w$|edit-bar-h$|safety-strip-h$|layers-btn-right$|alarm-banner-h$|hold-ms$|ctx-room$|ona-popup-tip-x$)", RegexOptions.Compiled);

    // Declarations: "    --sev-warn:   #f59e0b;" -> "--sev-warn".
    private static readonly Regex TokenDeclaration = new(@"(--[\w-]+)\s*:", RegexOptions.Compiled);

    // References: "rgba(var(--sev-warn-rgb), 0.5)" -> "--sev-warn-rgb".
    private static readonly Regex TokenReference = new(@"var\(\s*(--[\w-]+)", RegexOptions.Compiled);

    private static HashSet<string> TokensOf(string selector) =>
        TokenDeclaration.Matches(AppCss.RuleBody(selector)).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    [Test]
    public async Task EveryVarReference_ResolvesToADefinedToken()
    {
        var defined = TokenDeclaration.Matches(AppCss.Text).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

        var sources = new List<(string File, string Text)> { ("app.css", AppCss.Text) };
        foreach (var file in Directory.EnumerateFiles(RepoFiles.PathOf("OnaPlotter", "Components"), "*.razor*", SearchOption.AllDirectories))
            sources.Add((file, AppCss.WithoutComments(File.ReadAllText(file))));

        var undefined = sources
            .SelectMany(s => TokenReference.Matches(s.Text).Select(m => (s.File, Token: m.Groups[1].Value)))
            .Where(r => !defined.Contains(r.Token) && !ExternallyDefined.IsMatch(r.Token))
            .Select(r => $"{r.Token} in {Path.GetFileName(r.File)}")
            .Distinct()
            .ToList();

        await Assert.That(undefined).IsEmpty()
            .Because("an undefined token silently uses its fallback (or nothing), bypassing the theme and night palettes");
    }

    [Test]
    public async Task NightMode_RedefinesEveryTokenTheLightThemeRedefines()
    {
        var lightTokens = TokensOf(":root.theme-light").Union(TokensOf(":root.theme-effective-light"));
        var nightTokens = TokensOf(".night-mode-global");

        // A token the light theme has to retune is colour-bearing; if
        // night mode leaves it at the dark default, that dark value
        // (white ink, blue accent, bright severity) shows at night.
        var missing = lightTokens.Except(nightTokens).OrderBy(t => t, StringComparer.Ordinal).ToList();
        await Assert.That(missing).IsEmpty();
    }

    // A colour written out: "#ef4444", "#fff", "rgba(0, 0, 0, 0.5)",
    // "oklch(...)", or a named colour as (part of) a value.
    // "rgba(var(--sk-accent-rgb), 0.5)" and the system colours of forced
    // colours are none, nor is "var(--sk-red)".
    private static readonly Regex FixedColour = new(
        @"#(?:[0-9a-f]{8}|[0-9a-f]{6}|[0-9a-f]{3,4})(?![\w-])"
        + @"|\b(?:rgb|hsl|hwb|lab|lch|oklab|oklch)a?\(\s*[0-9.]"
        + @"|(?<![-\w.#])(?:" + string.Join('|', NamedColours()) + @")(?![-\w(])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // CSS spells every "gray" as "grey" too.
    private static IEnumerable<string> NamedColours() => Enum.GetValues<KnownColor>()
        .Where(c => c != KnownColor.Transparent && !Color.FromKnownColor(c).IsSystemColor)
        .Select(c => c.ToString())
        .SelectMany(name => new[] { name, name.Replace("Gray", "Grey", StringComparison.Ordinal) })
        .Distinct();

    // The value of a style attribute, of an element or a component, quoted as in
    // markup or in a C# string, past the quotes inside an "@(...)".
    private static readonly Regex StyleAttribute = new(
        @"style\s*=\s*(?<quote>\\?[""'])(?<css>(?:@\((?:[^()]|\((?:[^()]|\([^()]*\))*\))*\)|(?!\k<quote>).)*)\k<quote>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static IEnumerable<string> InlineStyles(string source) =>
        StyleAttribute.Matches(source).Select(m => m.Groups["css"].Value);

    private static IEnumerable<string> FixedColoursIn(string css) =>
        ColourDeclaration.Matches(Regex.Replace(css, @"url\([^)]*\)", ""))
            .Where(d => FixedColour.IsMatch(d.Groups["value"].Value))
            .Select(d => d.Value.Trim());

    [Test]
    [Arguments("color: #fff")]
    [Arguments("color: rgb(1, 2, 3)")]
    [Arguments("color: pink")]
    [Arguments("color: crimson")]
    [Arguments("color: cyan")]
    [Arguments("background: lightgrey")]
    [Arguments("color: oklch(0.7 0.1 200)")]
    [Arguments("color: oklab(0.7 0.1 0.1)")]
    [Arguments("color: lch(50% 40 20)")]
    [Arguments("color: lab(50% 40 20)")]
    [Arguments("color: hwb(90 10% 10%)")]
    public async Task TheColourGuard_Catches(string css) => await Assert.That(FixedColoursIn(css)).IsNotEmpty();

    // A colour made from a token is none.
    [Test]
    [Arguments("color: rgb(from var(--sk-accent) r g b / 0.5)")]
    [Arguments("color: oklch(from var(--sk-accent) l c h)")]
    public async Task TheColourGuard_Passes(string css) => await Assert.That(FixedColoursIn(css)).IsEmpty();

    [Test]
    [Arguments("""<div style="color: red">""")]
    [Arguments("""<NumberInput Style="color: red" />""")]
    [Arguments("""<div style="@(on ? "color: red" : "")">""")]
    [Arguments("""sb.Append("<path style=\"fill: red;\" />");""")]
    public async Task TheColourGuard_ReadsTheStyle_Of(string source) =>
        await Assert.That(InlineStyles(source).SelectMany(FixedColoursIn)).IsNotEmpty();

    // "color: #fff" -> property "color", value "#fff". A selector's colon
    // ("a:hover") ends in "{" and not in ";" or "}".
    private static readonly Regex ColourDeclaration = new(@"(?<![\w-])(?<name>[\w-]+)\s*:\s*(?<value>[^;{}]+)(?=[;}]|$)", RegexOptions.Compiled);

    // The app's own sources, without what a build leaves beside them.
    private static IEnumerable<string> SourceFiles(string pattern) =>
        new[] { "Components", "Engine", "Models", "Services", "Utilities" }
            .Select(folder => RepoFiles.PathOf("OnaPlotter", folder))
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories));

    private static IEnumerable<(string File, string Css)> StylesOutsideTheTokenFile()
    {
        string parts = RepoFiles.PathOf("OnaPlotter", "wwwroot", "css", "parts");
        string components = RepoFiles.PathOf("OnaPlotter", "Components");
        foreach (string file in Directory.EnumerateFiles(parts, "*.css")
                     .Where(f => Path.GetFileName(f) != "tokens.css")
                     .Concat(Directory.EnumerateFiles(components, "*.razor.css", SearchOption.AllDirectories)))
            yield return (Path.GetFileName(file), AppCss.WithoutComments(File.ReadAllText(file)));
        // Style attributes, in markup and in what C# builds.
        foreach (string file in SourceFiles("*.razor").Concat(SourceFiles("*.cs")))
            foreach (string css in InlineStyles(AppCss.WithoutComments(File.ReadAllText(file))))
                yield return (Path.GetFileName(file), css);
    }

    [Test]
    public async Task Colours_AreWrittenInTheTokenFileOnly()
    {
        var literals = StylesOutsideTheTokenFile()
            .SelectMany(s => FixedColoursIn(s.Css)
                // The boot screen is dark in every look, so its spinner takes the dark accent.
                .Where(d => !(s.File == "boot.css" && d.StartsWith("--sk-accent", StringComparison.Ordinal)))
                .Select(d => $"{s.File}: {d}"))
            .ToList();

        await Assert.That(literals).IsEmpty().Because("the light, high-contrast and night looks each have their own value");
    }

    [Test]
    public async Task TheAccent_IsWrittenInItsInk()
    {
        // The accent itself is too dim for text at night.
        var offenders = StylesOutsideTheTokenFile()
            .SelectMany(s => Regex.Matches(s.Css, @"(?<![\w-])color\s*:\s*var\(--sk-accent\)")
                .Select(d => $"{s.File}: {d.Value}"))
            .ToList();

        await Assert.That(offenders).IsEmpty().Because("--sk-accent-ink is the accent as text");
    }

    [Test]
    public async Task Corners_HaveOneOfThreeRadii()
    {
        // Besides the tokens: none, a circle, the parent's, the 1-2 px of a
        // small mark, and the boot screen's picture of the app's icon.
        var offenders = StylesOutsideTheTokenFile()
            .SelectMany(s => Regex.Matches(s.Css, @"(?<![\w-])border(?:-[a-z]+)*-radius\s*:\s*(?<value>[^;}]+)")
                .Where(d => !Regex.Replace(d.Groups["value"].Value, @"calc\(var\(--radius-\w+\) - \dpx\)|var\(--radius-(?:control|panel|pill)\)", "")
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .All(part => part is "0" or "50%" or "inherit" or "1px" or "2px" || (part == "18px" && s.File == "boot.css")))
                .Select(d => $"{s.File}: {d.Value.Trim()}"))
            .ToList();

        await Assert.That(offenders).IsEmpty();
    }

    [Test]
    public async Task Type_HasOneOfSixSizes()
    {
        // The HUD's and the instruments' cards have a scale of their own, tuned
        // per tier, the alarm banner is read from the helm, and the legend of the
        // lost chart shrinks in steps to keep every line.
        string[] ownScale = ["hud.css", "hud-cards.css", "route-card.css", "autopilot.css", "radar-card.css",
            "dashboard.css", "sail-steer.css", "alarm-banner.css", "chart-lost.css", "HudAutopilotCard.razor"];
        // 16 px: a field on touch, which iOS zooms into below. The rest: the
        // map's credit, the popup's cross, the zoom glyphs, a hidden label, and
        // a button without Bootstrap's size.
        string[] asWritten = ["font-size: 16px", "font-size: 9px", "font-size: 8px", "font-size: 0 !important",
            "font: 16px/var(--popup-cross) Tahoma, Verdana, sans-serif",
            "font: bold 22px/30px \"Lucida Console\", Monaco, monospace", "font: inherit", "font-size: inherit"];

        var offenders = StylesOutsideTheTokenFile()
            .Where(s => !ownScale.Contains(s.File))
            .SelectMany(s => Regex.Matches(s.Css, @"(?<![\w-])font(?:-size)?\s*:\s*(?<value>[^;{}]+?)\s*(?=[;}]|$)")
                .Where(d => !Regex.IsMatch(d.Groups["value"].Value, @"^(var\(--(text|figure)-[\w-]+\)|var\(--hud-font[\w-]*\)|[\d.]+em)$"))
                .Where(d => !asWritten.Contains(d.Value.Trim()))
                .Select(d => $"{s.File}: {d.Value.Trim()}"))
            .ToList();

        await Assert.That(offenders).IsEmpty();
    }

    [Test]
    public async Task SafeAreaInsets_AreReadByTheirTokensOnly()
    {
        // --app-height counts on the same tokens: an inset read beside them is a second truth.
        string outsideTokens = Regex.Replace(AppCss.Text, @"--safe-[\w-]+\s*:[^;}]*", "");

        await Assert.That(outsideTokens).DoesNotContain("env(safe-area-inset-");
    }

    [Test]
    public async Task BootstrapsButtons_AreNeitherInTheMarkupNorInTheStyles()
    {
        // Whole words: "map-btn" and "ap-btn" are other classes.
        static bool IsBootstraps(string word) => word == "btn" || word.StartsWith("btn-", StringComparison.Ordinal);

        var markup = Directory.EnumerateFiles(RepoFiles.PathOf("OnaPlotter", "Components"), "*.razor", SearchOption.AllDirectories)
            .Where(file => Regex.Matches(AppCss.WithoutComments(File.ReadAllText(file)), @"class=(""|')((?:@\((?:[^()]|\((?:[^()]|\([^()]*\))*\))*\)|(?!\1).)*)\1")
                .Any(m => Regex.Matches(m.Groups[2].Value, @"[\w-]+").Any(word => IsBootstraps(word.Value))))
            .Select(Path.GetFileName)
            .ToList();
        var styled = AppCss.Rules.Select(r => r.Selector)
            .Where(selector => Regex.Matches(selector, @"\.([\w-]+)").Any(m => IsBootstraps(m.Groups[1].Value)))
            .ToList();

        await Assert.That(markup).IsEmpty();
        await Assert.That(styled).IsEmpty();
    }

    [Test]
    public async Task WhateverFolds_ShowsTheOneArrow()
    {
        // The triangles that say closed or open (the ones up and down of a
        // tide or a move in a list are none), typed or escaped, and the markup
        // of a <summary>.
        var triangle = new Regex(@"[\u25B6\u25B8\u25BE]|\\u25B[68E]|&#x25B[68E];|&#96(?:54|56|62);", RegexOptions.IgnoreCase);
        var summary = new Regex(@"<summary\b.*?</summary>", RegexOptions.Singleline);

        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(RepoFiles.PathOf("OnaPlotter", "Components"), "*.razor", SearchOption.AllDirectories))
        {
            string markup = AppCss.WithoutComments(File.ReadAllText(file));
            offenders.AddRange(markup.Split('\n')
                .Where(line => triangle.IsMatch(line))
                .Select(line => $"{Path.GetFileName(file)}: {line.Trim()}"));
            // A doc comment's <summary> starts its line with "///".
            offenders.AddRange(summary.Matches(Regex.Replace(markup, @"(?m)^\s*///.*$", ""))
                .Where(m => !m.Value.Contains("fold-arrow", StringComparison.Ordinal))
                .Select(m => $"{Path.GetFileName(file)}: a <summary> without the arrow"));
        }
        if (triangle.IsMatch(AppCss.Text))
            offenders.Add("app.css draws a triangle of its own");

        await Assert.That(offenders).IsEmpty();
    }

    [Test]
    public async Task APageTitle_IsSizedByOneRule()
    {
        // "h1", ".app-page-header h1", "h1.mb-0"; and a class that is a page's title.
        var sizing = AppCss.Rules
            .Where(r => Regex.IsMatch(r.Selector, @"(?<![\w.-])h1\b|title\b.*h[12]\b|\.rawstream-title"))
            .Where(r => Regex.IsMatch(r.Body, @"(?<![\w-])font(?:-size)?\s*:"))
            .Select(r => r.Selector);

        await Assert.That(sizing).IsEquivalentTo(["h1"]);
    }

    [Test]
    public async Task LightTokenBlock_AppliesToSystemThemeOnlyOnALightOs()
    {
        // A bare ":root.theme-system" would paint the light palette onto
        // System on a dark OS.
        var systemSelectors = AppCss.Rules.Select(r => r.Selector)
            .Where(s => s.Contains("theme-system", StringComparison.Ordinal))
            .ToList();
        await Assert.That(systemSelectors).IsNotEmpty();
        foreach (string s in systemSelectors)
            await Assert.That(s).Contains(".theme-effective-light");
    }

    [Test]
    public async Task TheBootSpinner_IsLightOnItsDarkScreen_InEveryLookButNight()
    {
        // The boot screen has the dark theme's background in every theme; the
        // class of the night is on the document already as it shows.
        var dark = AppCss.Declarations(":root");
        var boot = AppCss.Declarations(":root:not(.night-mode-global) .boot-shell");

        await Assert.That(boot["--sk-accent"]).IsEqualTo(dark["--sk-accent"]);
        await Assert.That(boot["--sk-accent-rgb"]).IsEqualTo(dark["--sk-accent-rgb"]);
        await Assert.That(AppCss.RuleBody(".boot-shell")).DoesNotContain("--sk-accent");
    }

    private static HashSet<string> ChartBlock(string theme) => TokensOf($"[data-chart-theme=\"{theme}\"]");

    [Test]
    public async Task EveryColourTheChartAsksFor_IsAChartToken()
    {
        var dark = ChartBlock("dark");
        var asked = new[] { "Engine", "Utilities" }
            .SelectMany(folder => Directory.EnumerateFiles(RepoFiles.PathOf("OnaPlotter", folder), "*.cs", SearchOption.AllDirectories))
            // A CSS colour as code writes it: a string literal (comments
            // name examples, and other code writes style lengths).
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"""var\(\s*(--[\w-]+)"))
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        await Assert.That(asked.Count).IsGreaterThan(20);
        await Assert.That(asked.Except(dark).Order(StringComparer.Ordinal)).IsEmpty()
            .Because("the canvas reads its colours from its chart theme's block only");
    }

    [Test]
    public async Task TheChartThemes_HaveTheSameTokens_AllOfThemWithADarkAndANightValue()
    {
        var dark = ChartBlock("dark");
        var light = ChartBlock("light");
        var highContrast = ChartBlock("high-contrast");
        var night = TokensOf(".night-mode-global");

        await Assert.That(light).IsNotEmpty();
        await Assert.That(light.SetEquals(highContrast)).IsTrue();
        await Assert.That(light.Except(dark).Order(StringComparer.Ordinal)).IsEmpty();
        await Assert.That(light.Except(night).Order(StringComparer.Ordinal)).IsEmpty();
    }
}
