using Bunit;
using OnaPlotter.Components.Map.Layers;

namespace OnaPlotter.Tests.Components;

/// <summary>The slider of the Layers panel: a drag previews, the release
/// commits, and the parent's renders do not pull the knob back.</summary>
public class PercentSliderTests
{
    private readonly List<int> _previews = [];
    private readonly List<int> _commits = [];

    private IRenderedComponent<PercentSlider> Render(BunitContext ctx, int value) =>
        ctx.Render<PercentSlider>(p => p
            .Add(x => x.Label, "Opacity")
            .Add(x => x.AriaLabel, "Rain radar opacity")
            .Add(x => x.Min, 5)
            .Add(x => x.Max, 95)
            .Add(x => x.Value, value)
            .Add(x => x.OnPreview, _previews.Add)
            .Add(x => x.OnCommit, _commits.Add));

    private static (string? Knob, string Text) Shown(IRenderedComponent<PercentSlider> cut) =>
        (cut.Find("input").GetAttribute("value"), cut.Find(".slider-row-value").TextContent);

    [Test]
    public async Task Shows_Its_Value()
    {
        using var ctx = new BunitContext();
        await Assert.That(Shown(Render(ctx, 35))).IsEqualTo(("35", "35%"));
    }

    [Test]
    public async Task A_Drag_Previews_And_Does_Not_Commit()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, 50);

        cut.Find("input").Input("65");

        await Assert.That(Shown(cut)).IsEqualTo(("65", "65%"));
        await Assert.That(_previews).IsEquivalentTo([65]);
        await Assert.That(_commits).IsEmpty();
    }

    [Test]
    public async Task A_Drag_Without_A_Preview_Handler_Moves_The_Knob()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<PercentSlider>(p => p
            .Add(x => x.Min, 0)
            .Add(x => x.Max, 100)
            .Add(x => x.Value, 50));

        cut.Find("input").Input("65");

        await Assert.That(Shown(cut)).IsEqualTo(("65", "65%"));
    }

    [Test]
    public async Task The_Release_Commits()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, 50);

        cut.Find("input").Change("80");

        await Assert.That(Shown(cut)).IsEqualTo(("80", "80%"));
        await Assert.That(_commits).IsEquivalentTo([80]);
        await Assert.That(_previews).IsEmpty();
    }

    [Test]
    [Arguments("0", 5)]
    [Arguments("200", 95)]
    public async Task A_Value_Out_Of_Range_Is_Clamped(string input, int percent)
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, 50);

        cut.Find("input").Input(input);
        cut.Find("input").Change(input);

        await Assert.That(_previews).IsEquivalentTo([percent]);
        await Assert.That(_commits).IsEquivalentTo([percent]);
    }

    [Test]
    [Arguments("banana")]
    [Arguments("")]
    public async Task No_Number_Tells_Nothing(string input)
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, 50);

        cut.Find("input").Input(input);
        cut.Find("input").Change(input);

        await Assert.That(_previews).IsEmpty();
        await Assert.That(_commits).IsEmpty();
    }

    [Test]
    public async Task A_Render_With_The_Old_Value_Keeps_The_Dragged_Knob()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, 50);
        cut.Find("input").Input("65");

        cut.Render(p => p.Add(x => x.Value, 50));

        await Assert.That(Shown(cut)).IsEqualTo(("65", "65%"));
    }

    [Test]
    public async Task A_New_Value_From_Outside_Moves_The_Knob()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, 50);
        cut.Find("input").Input("65");

        cut.Render(p => p.Add(x => x.Value, 20));

        await Assert.That(Shown(cut)).IsEqualTo(("20", "20%"));
    }
}
