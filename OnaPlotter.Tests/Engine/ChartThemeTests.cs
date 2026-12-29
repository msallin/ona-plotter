using TUnit.Assertions.Enums;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Render;
using OnaPlotter.Tests.Engine.Layers.Regions;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine;

/// <summary><see cref="ChartTheme"/> and the layers' <see cref="ThemeColors"/>
/// that follow it: every colour once per change, for everyone, and never
/// for another reason.</summary>
public class ChartThemeTests
{
    private const string Token = "var(--theme-test, #010203)";
    private const string Other = "var(--theme-test-other, #040506)";

    private static int Reads(AnnotationRig rig, string token) => rig.Bridge.Log.Count(l => l == "color " + token);

    [Test]
    public async Task Two_Layers_Of_One_Token_Read_It_Once_Per_Change_And_Each_Hears_Of_It()
    {
        var rig = new AnnotationRig();
        rig.Bridge.Settle();
        rig.Bridge.ClearLog();
        int first = 0, second = 0;
        using var a = new ThemeColors(rig.Host, () => first++, Token);
        using var b = new ThemeColors(rig.Host, () => second++, Token, Other);
        await Assert.That(Reads(rig, Token)).IsEqualTo(1);

        var night = new Rgba(9, 8, 7, 255);
        rig.Bridge.Colors[Other] = night.Packed;
        rig.Host.Theme.Refresh();
        rig.Bridge.Settle();

        await Assert.That(Reads(rig, Token)).IsEqualTo(2);
        await Assert.That((first, second)).IsEqualTo((1, 1));
        await Assert.That(b[1]).IsEqualTo(night);
    }

    [Test]
    public async Task A_Look_That_Changes_No_Colour_Is_Still_Told_Once()
    {
        var rig = new AnnotationRig();
        rig.Bridge.Settle();
        int told = 0;
        using var colors = new ThemeColors(rig.Host, () => told++, Token);
        var before = colors[0];

        rig.Host.Theme.SetChoice(ChartThemeChoice.HighContrast);
        rig.Host.RequestFrame();
        rig.Bridge.Settle();

        await Assert.That((told, colors[0])).IsEqualTo((1, before));
        rig.Host.RequestFrame();
        rig.Bridge.Settle();
        await Assert.That(told).IsEqualTo(1);
    }

    [Test]
    public async Task A_Rebuild_Of_The_Label_Atlas_Reads_No_Colour_Again()
    {
        var rig = new AnnotationRig();
        rig.Host.AddLabelSource(new Map.FakeLabelSource(new OnaPlotter.Engine.Map.Labels.LabelCandidate(
            1, rig.Host.Camera.Center, 0, 0, OnaPlotter.Engine.Map.Labels.LabelAlign.Center,
            OnaPlotter.Engine.Map.Labels.LabelPriority.Danger, OnaPlotter.Engine.Map.Labels.LabelLook.CpaDanger, "Freya", 0)));
        rig.Bridge.Settle();
        int resets = rig.Bridge.LabelResets;
        rig.Bridge.ClearLog();

        rig.Glyphs.ThemeChanged();
        rig.Host.RequestFrame();
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.LabelResets).IsGreaterThan(resets);
        await Assert.That(rig.Bridge.Log.Where(l => l.StartsWith("color ", StringComparison.Ordinal))).IsEmpty();
    }

    [Test]
    public async Task The_Canvas_Carries_The_Theme_Before_A_Colour_Is_Read_From_It()
    {
        var bridge = new FakeGlBridge { HighContrastTheme = true };
        var theme = new ChartTheme(bridge);

        theme.Color(Token);
        theme.Color(Other);

        await Assert.That(bridge.CanvasTheme).IsEqualTo(ChartThemeKind.HighContrast);
        await Assert.That(bridge.Log).IsEquivalentTo(
            ["pageTheme", "chartTheme HighContrast", "color " + Token, "color " + Other], CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Kind_Is_The_Pages_And_Night_Mode_Goes_Before_It()
    {
        var bridge = new FakeGlBridge { LightTheme = true };
        var theme = new ChartTheme(bridge);
        await Assert.That(theme.Kind).IsEqualTo(ChartThemeKind.Light);

        // The page changes; the chart hears of it with the refresh.
        bridge.LightTheme = false;
        await Assert.That(theme.Kind).IsEqualTo(ChartThemeKind.Light);
        theme.Refresh();
        await Assert.That(theme.Kind).IsEqualTo(ChartThemeKind.Dark);

        bridge.LightTheme = true;
        bridge.ThrowOnPageTheme = true;
        theme.SetNight(true);
        await Assert.That(theme.Kind).IsEqualTo(ChartThemeKind.Night);

        bridge.ThrowOnPageTheme = false;
        theme.SetNight(false);
        await Assert.That(theme.Kind).IsEqualTo(ChartThemeKind.Light);
    }

    [Test]
    [MatrixDataSource]
    public async Task The_Look_Is_Nights_Else_The_Choices_Else_The_Pages(
        [Matrix] bool night,
        [Matrix] ChartThemeChoice choice,
        [Matrix(ChartThemeKind.Dark, ChartThemeKind.Light, ChartThemeKind.HighContrast)] ChartThemeKind page)
    {
        var bridge = new FakeGlBridge
        {
            LightTheme = page == ChartThemeKind.Light,
            HighContrastTheme = page == ChartThemeKind.HighContrast,
        };
        var theme = new ChartTheme(bridge);
        theme.SetNight(night);

        theme.SetChoice(choice);

        var expected = night ? ChartThemeKind.Night : choice switch
        {
            ChartThemeChoice.SameAsApp => page,
            ChartThemeChoice.Dark => ChartThemeKind.Dark,
            ChartThemeChoice.Light => ChartThemeKind.Light,
            _ => ChartThemeKind.HighContrast,
        };
        await Assert.That(theme.Kind).IsEqualTo(expected);
        await Assert.That(bridge.CanvasTheme).IsEqualTo(expected);
    }

    [Test]
    public async Task A_Choice_Changes_The_Colours_Only_Where_It_Changes_The_Look()
    {
        var bridge = new FakeGlBridge { LightTheme = true };
        var theme = new ChartTheme(bridge);
        theme.Color(Token);
        int changes = 0;
        theme.Changed += () => changes++;

        // The page's own look, chosen: nothing changes.
        theme.SetChoice(ChartThemeChoice.Light);
        await Assert.That(changes).IsEqualTo(0);

        theme.SetChoice(ChartThemeChoice.Dark);
        theme.Color(Token);
        theme.SetChoice(ChartThemeChoice.Dark);
        await Assert.That((changes, theme.Kind)).IsEqualTo((1, ChartThemeKind.Dark));
        await Assert.That(bridge.Log.Count(l => l == "color " + Token)).IsEqualTo(2);

        // The page changes under a chart with a theme of its own: its colours
        // are read again, and its look stays.
        bridge.LightTheme = false;
        theme.Refresh();
        await Assert.That(theme.Kind).IsEqualTo(ChartThemeKind.Dark);
    }

    [Test]
    public async Task Night_Mode_Keeps_The_Choice_For_Afterwards()
    {
        var theme = new ChartTheme(new FakeGlBridge());
        theme.SetNight(true);
        int changes = 0;
        theme.Changed += () => changes++;

        theme.SetChoice(ChartThemeChoice.HighContrast);
        await Assert.That((changes, theme.Kind)).IsEqualTo((0, ChartThemeKind.Night));

        theme.SetNight(false);
        await Assert.That(theme.Kind).IsEqualTo(ChartThemeKind.HighContrast);
    }

    [Test]
    public async Task A_Chosen_Theme_Is_On_The_Canvas_Before_A_Colour_Is_Read_And_The_Page_Is_Not_Asked()
    {
        var bridge = new FakeGlBridge { ThrowOnPageTheme = true };
        var theme = new ChartTheme(bridge);

        theme.SetChoice(ChartThemeChoice.HighContrast);
        theme.Refresh();
        bridge.ThrowOnPageTheme = false;
        bridge.ClearLog();
        theme.Color(Token);

        await Assert.That(bridge.CanvasTheme).IsEqualTo(ChartThemeKind.HighContrast);
        await Assert.That(bridge.Log).IsEquivalentTo(["color " + Token], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Refresh_Is_Counted_Though_The_Look_Cannot_Be_Read()
    {
        var bridge = new FakeGlBridge();
        var theme = new ChartTheme(bridge);
        _ = theme.Kind;
        long before = theme.Version;
        int changes = 0;
        theme.Changed += () => changes++;
        bridge.ThrowOnPageTheme = true;

        await Assert.That(theme.Refresh).ThrowsException();

        await Assert.That(theme.Version).IsGreaterThan(before);
        await Assert.That(changes).IsEqualTo(1);
    }

    // The page tells of night mode before it has its night class, then again
    // once it has: the look is the same both times, the colours are not.
    [Test]
    public async Task A_Refresh_Reads_The_Colours_Again_Though_The_Look_Is_The_Same()
    {
        var bridge = new FakeGlBridge();
        var theme = new ChartTheme(bridge);
        theme.SetNight(true);
        var early = theme.Color(Token);

        var night = new Rgba(9, 8, 7, 255);
        bridge.Colors[Token] = night.Packed;
        theme.Refresh();

        await Assert.That(theme.Kind).IsEqualTo(ChartThemeKind.Night);
        await Assert.That(theme.Color(Token)).IsNotEqualTo(early);
        await Assert.That(theme.Color(Token)).IsEqualTo(night);
    }

    [Test]
    public async Task A_Choice_Whose_Look_Cannot_Be_Read_Is_Taken_When_Asked_Again()
    {
        var rig = new AnnotationRig();
        rig.Host.Theme.SetChoice(ChartThemeChoice.Dark);
        rig.Host.Theme.Refresh();
        long version = rig.Host.Theme.Version;
        rig.Bridge.LightTheme = true;

        rig.Bridge.ThrowOnNextPageTheme = true;
        await Assert.That(() => rig.Host.Theme.SetChoice(ChartThemeChoice.SameAsApp)).Throws<InvalidOperationException>();
        await Assert.That(rig.Host.Theme.Choice).IsEqualTo(ChartThemeChoice.Dark);

        rig.Host.Theme.SetChoice(ChartThemeChoice.SameAsApp);
        await Assert.That(rig.Host.Theme.Kind).IsEqualTo(ChartThemeKind.Light);
        await Assert.That(rig.Host.Theme.Version).IsGreaterThan(version);
    }
}
