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
    public async Task Two_Layers_Of_One_Token_Read_It_Once_Per_Change_And_Hear_Only_Of_Their_Own()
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
        await Assert.That((first, second)).IsEqualTo((0, 1));
        await Assert.That(b[1]).IsEqualTo(night);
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
}
