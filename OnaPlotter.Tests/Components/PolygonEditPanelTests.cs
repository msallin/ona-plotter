using Bunit;
using Microsoft.AspNetCore.Components;
using OnaPlotter.Components.Map;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for PolygonEditPanel. Mirrors RouteEditPanelTests because
/// the two panels share a shape (name + coord list + undo / save / cancel);
/// the difference is that Save stays disabled until there are 3 vertices.
/// </summary>
public class PolygonEditPanelTests
{
    [Test]
    public async Task Save_Button_Disabled_Below_Three_Vertices()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<PolygonEditPanel>(p => p
            .Add(x => x.Coords, new double[][]
            {
                new[] { 47.4, 8.5 },
                new[] { 47.5, 8.5 },
            }));

        // Save is the .active button in the bar.
        var save = cut.Find("button.map-btn.active");
        await Assert.That(save.HasAttribute("disabled")).IsTrue();
    }

    [Test]
    public async Task Save_Button_Enabled_At_Three_Vertices()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<PolygonEditPanel>(p => p
            .Add(x => x.Coords, new double[][]
            {
                new[] { 47.4, 8.5 },
                new[] { 47.5, 8.5 },
                new[] { 47.5, 8.6 },
            }));

        var save = cut.Find("button.map-btn.active");
        await Assert.That(save.HasAttribute("disabled")).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task While_Saving_Cancel_Works_And_Once_It_Is_Slow_Stop_Waiting(bool isSlow)
    {
        using var ctx = new Bunit.BunitContext();
        List<string> raised = [];
        var cut = ctx.Render<PolygonEditPanel>(p => p
            .Add(x => x.Saving, true)
            .Add(x => x.IsSaveSlow, isSlow)
            .Add(x => x.Coords, new double[][] { [47.4, 8.5], [47.5, 8.5], [47.5, 8.6] })
            .Add(x => x.OnCancel, () => raised.Add("Cancel"))
            .Add(x => x.OnStopWaiting, () => raised.Add("Stop waiting")));

        foreach (var button in cut.FindAll("button.map-btn, button.route-edit-wp-remove").Where(b => !b.HasAttribute("disabled"))) button.Click();

        await Assert.That(raised).IsEquivalentTo(isSlow ? ["Cancel", "Stop waiting"] : (string[])["Cancel"]);
    }

    [Test]
    public async Task Renders_Numbered_Vertex_List()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<PolygonEditPanel>(p => p
            .Add(x => x.Coords, new double[][]
            {
                new[] { 47.40, 8.50 },
                new[] { 47.41, 8.51 },
                new[] { 47.42, 8.50 },
            }));

        var rows = cut.FindAll(".route-edit-wp-row");
        await Assert.That(rows.Count).IsEqualTo(3);
        await Assert.That(cut.Find(".route-edit-list-count").TextContent.Trim()).IsEqualTo("3");
    }

    [Test]
    public async Task Remove_Button_Fires_With_Correct_Index()
    {
        using var ctx = new Bunit.BunitContext();
        int? removed = null;
        var cut = ctx.Render<PolygonEditPanel>(p => p
            .Add(x => x.Coords, new double[][]
            {
                new[] { 47.40, 8.50 },
                new[] { 47.41, 8.51 },
                new[] { 47.42, 8.50 },
            })
            .Add(x => x.OnRemoveVertex, EventCallback.Factory.Create<int>(this, i => removed = i)));

        cut.FindAll(".route-edit-wp-remove")[2].Click();
        await Assert.That(removed).IsEqualTo(2);
    }

    [Test]
    public async Task NameInput_Raises_NameChanged()
    {
        using var ctx = new Bunit.BunitContext();
        string? captured = null;
        var cut = ctx.Render<PolygonEditPanel>(p => p
            .Add(x => x.Name, "")
            .Add(x => x.NameChanged, EventCallback.Factory.Create<string>(this, v => captured = v)));

        cut.Find("input.route-name-input").Input("Kelp patch");
        await Assert.That(captured).IsEqualTo("Kelp patch");
    }

    [Test]
    public async Task Undo_And_Cancel_Fire_Callbacks()
    {
        using var ctx = new Bunit.BunitContext();
        int undo = 0, cancel = 0;
        var cut = ctx.Render<PolygonEditPanel>(p => p
            .Add(x => x.OnUndo, EventCallback.Factory.Create(this, () => undo++))
            .Add(x => x.OnCancel, EventCallback.Factory.Create(this, () => cancel++)));

        foreach (var b in cut.FindAll("button.map-btn"))
        {
            if (b.TextContent.Contains("Undo")) b.Click();
            if (b.TextContent.Contains("Cancel")) b.Click();
        }

        await Assert.That(undo).IsEqualTo(1);
        await Assert.That(cancel).IsEqualTo(1);
    }

    [Test]
    public async Task IsHazard_Defaults_To_Unchecked()
    {
        // Existing decorative regions must NOT silently become hazards
        // when the panel is mounted with default parameters. Pin so a
        // future refactor that flips the [Parameter] default surfaces.
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<PolygonEditPanel>();

        var checkbox = cut.Find(".route-edit-hazard input[type=\"checkbox\"]");
        await Assert.That(checkbox.HasAttribute("checked")).IsFalse();
    }

    [Test]
    public async Task IsHazard_Renders_As_Checked_When_Parameter_Is_True()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<PolygonEditPanel>(p => p
            .Add(x => x.IsHazard, true));

        var checkbox = cut.Find(".route-edit-hazard input[type=\"checkbox\"]");
        await Assert.That(checkbox.HasAttribute("checked")).IsTrue();
    }

    [Test]
    public async Task IsHazard_Toggle_Raises_IsHazardChanged_With_New_Value()
    {
        // Bound via parent-owns-state pattern (see RouteEditPanel
        // NameChanged): the panel doesn't mutate the [Parameter]
        // directly, just bubbles the new bool. Pin both directions.
        using var ctx = new Bunit.BunitContext();
        bool? captured = null;
        var cut = ctx.Render<PolygonEditPanel>(p => p
            .Add(x => x.IsHazard, false)
            .Add(x => x.IsHazardChanged, EventCallback.Factory.Create<bool>(this, v => captured = v)));

        // Tick on.
        cut.Find(".route-edit-hazard input[type=\"checkbox\"]").Change(true);
        await Assert.That(captured.HasValue).IsTrue();
        await Assert.That(captured!.Value).IsTrue();

        // Re-render with the parent's new state, then tick off.
        cut.Render(p => p.Add(x => x.IsHazard, true));
        cut.Find(".route-edit-hazard input[type=\"checkbox\"]").Change(false);
        await Assert.That(captured!.Value).IsFalse();
    }

    [Test]
    public async Task Hint_Shows_Only_While_No_Vertices()
    {
        // Same empty state as the route panel: the hint goes with the
        // first vertex and comes back when the last one is removed.
        using var ctx = new Bunit.BunitContext();

        var none = ctx.Render<PolygonEditPanel>(p => p.Add(x => x.Coords, null));
        await Assert.That(none.FindAll(".route-edit-hint").Count).IsEqualTo(1);

        var one = ctx.Render<PolygonEditPanel>(p => p.Add(x => x.Coords, new[] { new[] { 47.4, 8.5 } }));
        await Assert.That(one.FindAll(".route-edit-hint").Count).IsEqualTo(0);

        one.Render(p => p.Add(x => x.Coords, System.Array.Empty<double[]>()));
        await Assert.That(one.FindAll(".route-edit-hint").Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(1, "1 of 3 vertices")]
    [Arguments(2, "2 of 3 vertices")]
    public async Task Stats_Count_Toward_Three_Below_The_Minimum(int vertices, string expected)
    {
        // The hint ("Needs at least 3") is gone after the first vertex
        // and a touch screen shows no title on the disabled Save, so the
        // stats say how far the helm is from a saveable region.
        using var ctx = new Bunit.BunitContext();
        var coords = Enumerable.Range(0, vertices).Select(i => new[] { 47.4 + i * 0.01, 8.5 }).ToArray();
        var cut = ctx.Render<PolygonEditPanel>(p => p
            .Add(x => x.Coords, coords)
            .Add(x => x.Stats, $"{vertices} vertices"));

        await Assert.That(cut.Find(".route-edit-stats").TextContent.Trim()).IsEqualTo(expected);
    }

    [Test]
    [Arguments(0, "0 vertices")]
    [Arguments(3, "3 vertices / 1.2 ha")]
    [Arguments(12, "12 vertices / 40 ha")]
    public async Task Stats_Show_The_Parent_Text_Otherwise(int vertices, string stats)
    {
        // No vertices: the hint explains the minimum. Three or more: the
        // parent's count and area.
        using var ctx = new Bunit.BunitContext();
        var coords = Enumerable.Range(0, vertices).Select(i => new[] { 47.4 + i * 0.01, 8.5 }).ToArray();
        var cut = ctx.Render<PolygonEditPanel>(p => p
            .Add(x => x.Coords, coords)
            .Add(x => x.Stats, stats));

        await Assert.That(cut.Find(".route-edit-stats").TextContent.Trim()).IsEqualTo(stats);
    }
}
