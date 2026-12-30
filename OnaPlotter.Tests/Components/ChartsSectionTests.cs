using OnaPlotter.Utilities;
using OnaPlotter.Engine.Render;
using Bunit;
using Microsoft.AspNetCore.Components;
using OnaPlotter.Components.Map.Layers;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for ChartsSection. Every chart row renders with
/// the same shape (checkbox + name + up/down arrows); the arrows
/// are disabled for charts that aren't in the draw stack or are
/// at its ends. These tests pin:
/// - rendering-dot glyph only on enabled rows
/// - both arrows disabled when the chart isn't rendering
/// - boundary disabled state when rendering (top / bottom of stack)
/// - what the up / down arrows hand over
/// Section defaults to collapsed; tests expand it by clicking the
/// SectionHeader first.
/// </summary>
public class ChartsSectionTests
{
    private static SignalkChart Chart(string id, string name) =>
        new() { Identifier = id, Name = name, Url = $"https://tile.example/{id}/{{z}}/{{x}}/{{y}}" };

    private static IRenderedComponent<ChartsSection> RenderExpanded(
        Bunit.BunitContext ctx,
        SignalkChart[] charts,
        HashSet<string> enabled,
        EventCallback<(SignalkChart, SignalkChart, bool)> onReorder = default)
    {
        var cut = ctx.Render<ChartsSection>(p => p
            .Add(x => x.Charts, charts)
            .Add(x => x.Enabled, enabled)
            .Add(x => x.OnReorder, onReorder));
        cut.Find(".section-toggle").Click();
        return cut;
    }

    [Test]
    public async Task Rendering_Dot_Only_On_Enabled_Rows()
    {
        // Every row renders, but only enabled charts carry the
        // .chart-rendering-dot glyph next to their name. There is no
        // row highlight, so the dot is the sole signal that a chart
        // is on the map.
        using var ctx = new Bunit.BunitContext();
        var charts = new[] { Chart("a", "A"), Chart("b", "B"), Chart("c", "C") };
        var enabled = new HashSet<string> { "a", "c" };  // b disabled
        var cut = RenderExpanded(ctx, charts, enabled);

        var rows = cut.FindAll(".chart-item");
        await Assert.That(rows.Count).IsEqualTo(3);
        // Row order matches Charts[] (A, B, C).
        await Assert.That(rows[0].QuerySelector(".chart-rendering-dot")).IsNotNull();
        await Assert.That(rows[1].QuerySelector(".chart-rendering-dot")).IsNull();
        await Assert.That(rows[2].QuerySelector(".chart-rendering-dot")).IsNotNull();
    }

    [Test]
    public async Task Reorder_Buttons_Disabled_When_Not_Rendering()
    {
        // A chart that's in the quick bar but not currently drawn
        // on the map has no stack position; both arrows disabled.
        using var ctx = new Bunit.BunitContext();
        var charts = new[] { Chart("a", "A"), Chart("b", "B") };
        var enabled = new HashSet<string> { "a" };  // only a renders
        var cut = RenderExpanded(ctx, charts, enabled);

        var rowB = cut.FindAll(".chart-item")[1];
        var btns = rowB.QuerySelectorAll(".chart-reorder-btn");
        await Assert.That(btns[0].HasAttribute("disabled")).IsTrue();
        await Assert.That(btns[1].HasAttribute("disabled")).IsTrue();
    }

    [Test]
    public async Task Reorder_Buttons_Boundary_Disabled_State()
    {
        using var ctx = new Bunit.BunitContext();
        var charts = new[] { Chart("a", "A"), Chart("b", "B"), Chart("c", "C") };
        var enabled = new HashSet<string> { "a", "b", "c" };
        var cut = RenderExpanded(ctx, charts, enabled);

        var rows = cut.FindAll(".chart-item");
        var aBtns = rows[0].QuerySelectorAll(".chart-reorder-btn");
        var bBtns = rows[1].QuerySelectorAll(".chart-reorder-btn");
        var cBtns = rows[2].QuerySelectorAll(".chart-reorder-btn");

        // A = top of list: up disabled, down OK.
        await Assert.That(aBtns[0].HasAttribute("disabled")).IsTrue();
        await Assert.That(aBtns[1].HasAttribute("disabled")).IsFalse();
        // B = middle: both enabled.
        await Assert.That(bBtns[0].HasAttribute("disabled")).IsFalse();
        await Assert.That(bBtns[1].HasAttribute("disabled")).IsFalse();
        // C = bottom of list: up OK, down disabled.
        await Assert.That(cBtns[0].HasAttribute("disabled")).IsFalse();
        await Assert.That(cBtns[1].HasAttribute("disabled")).IsTrue();
    }

    [Test]
    [Arguments(0, "a", true)] // up
    [Arguments(1, "d", false)] // down
    public async Task An_Arrow_Hands_Over_The_Next_Drawn_Chart_The_List_Shows(int button, string neighbour, bool inFront)
    {
        using var ctx = new Bunit.BunitContext();
        (SignalkChart Chart, SignalkChart Neighbour, bool InFront)? captured = null;
        var charts = new[] { Chart("a", "A"), Chart("off", "Off"), Chart("b", "B"), Chart("off 2", "Off 2"), Chart("d", "D") };
        var cb = EventCallback.Factory.Create<(SignalkChart, SignalkChart, bool)>(this, t => captured = t);
        var cut = RenderExpanded(ctx, charts, ["a", "b", "d"], cb);

        cut.FindAll(".chart-item")[2].QuerySelectorAll(".chart-reorder-btn")[button].Click();

        await Assert.That((captured?.Chart.Identifier, captured?.Neighbour.Identifier, captured?.InFront))
            .IsEqualTo(("b", neighbour, inFront));
    }

    [Test]
    public async Task No_Arrow_Leads_From_An_Overlay_To_A_Base_Chart()
    {
        // Overlays are drawn above the base charts whatever the order.
        using var ctx = new Bunit.BunitContext();
        var charts = new[] { Chart("one-overlay", "1"), Chart("two-overlay", "2"), Chart("a", "A"), Chart("b", "B") };
        var cut = RenderExpanded(ctx, charts, [.. charts.Select(c => c.Identifier)]);

        var enabled = cut.FindAll(".chart-reorder-btn").Select(b => !b.HasAttribute("disabled"));

        await Assert.That(enabled).IsEquivalentTo(
            [false, true, true, false, false, true, true, false], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(null, 12, "z1-12")]
    [Arguments(3, null, "z3-18")]
    [Arguments(null, null, null)]
    public async Task A_Row_Tells_The_Zooms_The_Chart_Is_Drawn_At(int? min, int? max, string? text)
    {
        using var ctx = new Bunit.BunitContext();
        var chart = Chart("a", "A");
        (chart.MinZoom, chart.MaxZoom) = (min, max);

        var cut = RenderExpanded(ctx, [chart], []);

        await Assert.That(cut.FindAll(".chart-item .chart-desc").SingleOrDefault()?.TextContent).IsEqualTo(text);
    }

    [Test]
    public async Task Vector_Chart_Row_Greyed_With_Badge_And_Disabled_Checkbox()
    {
        // A pbf chart is listed so the helm sees the server has it, but
        // cannot be ticked: the badge says why. The raster row beside it
        // is unchanged.
        using var ctx = new Bunit.BunitContext();
        var vector = new SignalkChart
        {
            Identifier = "v", Name = "Vector", Type = "tilelayer", Format = "pbf",
            TilemapUrl = "/signalk/chart-tiles/v/{z}/{x}/{y}",
        };
        var charts = new[] { Chart("a", "A"), vector };
        var cut = ctx.Render<ChartsSection>(p => p
            .Add(x => x.Charts, charts)
            .Add(x => x.Enabled, new HashSet<string>())
            // The persisted quick-bar set names the vector chart.
            .Add(x => x.QuickBarCharts, new HashSet<string> { "a", "v" }));
        cut.Find(".section-toggle").Click();

        var rows = cut.FindAll(".chart-item");
        var raster = rows[0];
        var vec = rows[1];
        await Assert.That(raster.ClassList.Contains("chart-item-unsupported")).IsFalse();
        await Assert.That(raster.QuerySelector(".chart-format-badge")).IsNull();
        var rasterBox = raster.QuerySelector("input[type=checkbox]")!;
        await Assert.That(rasterBox.HasAttribute("disabled")).IsFalse();
        await Assert.That(rasterBox.HasAttribute("checked")).IsTrue();

        await Assert.That(vec.ClassList.Contains("chart-item-unsupported")).IsTrue();
        await Assert.That(vec.QuerySelector(".chart-format-badge")!.TextContent).IsEqualTo("Vector");
        await Assert.That(vec.GetAttribute("title")).IsEqualTo("Vector: only S-57 vector charts are supported");
        // Visible text too: the helm's touch screens show no tooltip.
        await Assert.That(vec.QuerySelector(".chart-refusal")!.TextContent).IsEqualTo("only S-57 vector charts are supported");
        await Assert.That(raster.QuerySelector(".chart-refusal")).IsNull();
        var vecBox = vec.QuerySelector("input[type=checkbox]")!;
        await Assert.That(vecBox.HasAttribute("disabled")).IsTrue();
        await Assert.That(vecBox.HasAttribute("checked")).IsFalse();
    }

    // ---- Saved, not drawn ----

    [Test]
    public async Task Saved_Not_Drawn_Rows_Show_Why_And_Remove_Fires_The_Id()
    {
        // The server is down: the saved chart has no row of its own to
        // untick, so its "saved, not drawn" row carries a Remove.
        using var ctx = new Bunit.BunitContext();
        string? removed = null;
        var cut = ctx.Render<ChartsSection>(p => p
            .Add(x => x.Charts, new[] { Chart("osm", "OSM") })
            .Add(x => x.Enabled, new HashSet<string> { "osm" })
            .Add(x => x.SavedNotDrawn, new[]
            {
                new OnaPlotter.Services.Map.ChartLayerController.SavedChart("sk-a", "sk-a", "not offered by the server right now"),
            })
            .Add(x => x.OnRemoveSaved, EventCallback.Factory.Create<string>(this, id => removed = id)));
        cut.Find(".section-toggle").Click();

        await Assert.That(cut.Find(".chart-saved-title").TextContent).IsEqualTo("Saved, not drawn");
        var row = cut.Find(".chart-saved-item");
        await Assert.That(row.QuerySelector(".chart-name")!.TextContent).IsEqualTo("sk-a");
        await Assert.That(row.QuerySelector(".chart-desc")!.TextContent).IsEqualTo("not offered by the server right now");
        // The saved row is not a chart row (those count the catalogue).
        await Assert.That(cut.FindAll(".chart-item").Count).IsEqualTo(1);

        row.QuerySelector(".chart-saved-remove")!.Click();
        await Assert.That(removed).IsEqualTo("sk-a");
    }

    [Test]
    public async Task Section_Shows_For_Saved_Rows_Alone()
    {
        // Nothing listed in view, but a saved chart can't be drawn: the
        // section still shows, so the helm can remove it.
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<ChartsSection>(p => p
            .Add(x => x.Charts, Array.Empty<SignalkChart>())
            .Add(x => x.Enabled, new HashSet<string>())
            .Add(x => x.SavedNotDrawn, new[]
            {
                new OnaPlotter.Services.Map.ChartLayerController.SavedChart("v1", "Vector", "only S-57 vector charts are supported"),
            }));

        await Assert.That(cut.FindAll(".section-toggle").Count).IsEqualTo(1);
    }

    [Test]
    public async Task No_Saved_Rows_Without_Saved_Undrawn_Charts()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderExpanded(ctx, [Chart("a", "A")], ["a"]);

        await Assert.That(cut.FindAll(".chart-saved-title").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll(".chart-saved-item").Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_Listed_Chart_That_Cannot_Be_Drawn_Joins_The_Saved_Rows()
    {
        // The server now describes the saved chart as one Ona can't draw:
        // it keeps its row and gets a saved one while the panel is open.
        using var ctx = new Bunit.BunitContext();
        var cut = RenderExpanded(ctx, [Chart("a", "A"), Chart("b", "B")], ["a"]);

        cut.Render(p => p.Add(x => x.SavedNotDrawn,
            [new OnaPlotter.Services.Map.ChartLayerController.SavedChart("a", "A", "only S-57 vector charts are supported")]));

        await Assert.That(cut.FindAll(".chart-item").Count).IsEqualTo(2);
        await Assert.That(cut.FindAll(".chart-saved-item").Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_Vector_Base_Map_Can_Be_Ticked_And_Says_That_It_Waits_Once_Switched_On(bool switchedOn)
    {
        // Without an address; nothing looks for one until it is switched on.
        const string Waiting = "looking up its tiles; it appears once the internet answers";
        using var ctx = new Bunit.BunitContext();
        var cut = RenderExpanded(ctx, [OnaPlotter.Utilities.BuiltInCharts.VectorBase(null)], []);
        if (switchedOn)
            cut.Render(p => p.Add(x => x.SavedNotDrawn,
                [new OnaPlotter.Services.Map.ChartLayerController.SavedChart("osm-vector", "OpenStreetMap vector", Waiting)]));

        var row = cut.Find(".chart-item");
        await Assert.That(row.QuerySelector("input")!.HasAttribute("disabled")).IsFalse();
        await Assert.That(row.QuerySelector(".chart-format-badge")!.TextContent).IsEqualTo("Vector");
        await Assert.That(row.TextContent).Contains("Not a nautical chart");
        await Assert.That(row.TextContent.Contains(Waiting)).IsEqualTo(switchedOn);
    }

    [Test]
    public async Task An_S57_Chart_Can_Be_Ticked_And_Says_What_It_Does_Not_Show()
    {
        using var ctx = new Bunit.BunitContext();
        var enc = Chart("enc", "NOAA ENC");
        (enc.Type, enc.Format) = ("S-57", "pbf");
        var cut = RenderExpanded(ctx, [enc, Chart("a", "A")], []);

        var row = cut.Find(".chart-item");
        await Assert.That(row.QuerySelector("input")!.HasAttribute("disabled")).IsFalse();
        await Assert.That(row.QuerySelector(".chart-format-badge")!.TextContent).IsEqualTo("S-57");
        await Assert.That(row.QuerySelector(".chart-not-shown")!.TextContent).Contains("Sectors of lights, landmarks and restricted areas are not drawn");
        // Of other charts nobody expects it.
        await Assert.That(cut.FindAll(".chart-not-shown").Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(ChartThemeKind.Dark, true, 150, 100, true)]
    [Arguments(ChartThemeKind.Dark, true, 80, 90, false)]
    [Arguments(ChartThemeKind.Dark, false, 150, 150, false)]
    [Arguments(ChartThemeKind.Light, true, 80, 80, true)]
    [Arguments(ChartThemeKind.Light, false, 70, 100, true)]
    [Arguments(ChartThemeKind.Night, true, 90, 100, true)]
    public async Task A_Note_Says_When_The_Base_Charts_Take_Less_Than_The_Sliders_Say(
        ChartThemeKind look, bool electronic, int contrast, int brightness, bool shown)
    {
        using var ctx = new Bunit.BunitContext();
        var limits = ChartFilterLimits.For(look, depths: electronic, palettes: electronic || look == ChartThemeKind.Light);
        var cut = ctx.Render<ChartsSection>(p => p
            .Add(x => x.Charts, [Chart("a", "A")])
            .Add(x => x.Enabled, [])
            .Add(x => x.FilterLimits, limits)
            .Add(x => x.Filter, new ChartFilter(contrast, 100, brightness)));
        cut.Find(".section-toggle").Click();

        await Assert.That(cut.FindAll(".chart-filter-limit").Count).IsEqualTo(shown ? 1 : 0);
    }

    private static IRenderedComponent<ChartsSection> RenderSliders(Bunit.BunitContext ctx, ChartFilter filter,
        List<ChartFilter>? previews = null, List<ChartFilter>? commits = null)
    {
        var cut = ctx.Render<ChartsSection>(p => p
            .Add(x => x.Charts, [Chart("a", "A")])
            .Add(x => x.Enabled, [])
            .Add(x => x.Filter, filter)
            .Add(x => x.OnFilterPreview, f => previews?.Add(f))
            .Add(x => x.OnFilterCommit, f => commits?.Add(f)));
        cut.Find(".section-toggle").Click();
        return cut;
    }

    [Test]
    [Arguments("Chart contrast", 70, 120, 130)]
    [Arguments("Chart saturation", 110, 70, 130)]
    [Arguments("Chart brightness", 110, 120, 70)]
    public async Task A_Slider_Changes_Its_Own_Part_Of_The_Filter(string slider, int contrast, int saturation, int brightness)
    {
        using var ctx = new Bunit.BunitContext();
        List<ChartFilter> previews = [], commits = [];
        var cut = RenderSliders(ctx, new ChartFilter(110, 120, 130), previews, commits);

        cut.Find($"input[aria-label='{slider}']").Input("70");
        cut.Find($"input[aria-label='{slider}']").Change("70");

        var expected = new ChartFilter(contrast, saturation, brightness);
        await Assert.That(previews).IsEquivalentTo([expected]);
        await Assert.That(commits).IsEquivalentTo([expected]);
    }

    [Test]
    public async Task Reset_Commits_The_Default()
    {
        using var ctx = new Bunit.BunitContext();
        List<ChartFilter> commits = [];
        var cut = RenderSliders(ctx, new ChartFilter(110, 120, 130), commits: commits);

        cut.Find(".chart-filter-reset").Click();

        await Assert.That(commits).IsEquivalentTo([ChartFilter.None]);
    }

    [Test]
    public async Task Reset_Is_Off_Until_A_Slider_Leaves_The_Default()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSliders(ctx, ChartFilter.None);
        await Assert.That(cut.Find(".chart-filter-reset").HasAttribute("disabled")).IsTrue();

        cut.Find("input[aria-label='Chart contrast']").Input("120");

        await Assert.That(cut.Find(".chart-filter-reset").HasAttribute("disabled")).IsFalse();
    }

    [Test]
    public async Task The_Note_On_The_Limits_Follows_A_Drag()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<ChartsSection>(p => p
            .Add(x => x.Charts, [Chart("a", "A")])
            .Add(x => x.Enabled, [])
            .Add(x => x.Filter, new ChartFilter(90, 100, 100))
            .Add(x => x.FilterLimits, ChartFilterLimits.For(ChartThemeKind.Dark, depths: true, palettes: true)));
        cut.Find(".section-toggle").Click();

        cut.Find("input[aria-label='Chart contrast']").Input("130");
        await Assert.That(cut.FindAll(".chart-filter-limit").Count).IsEqualTo(1);

        cut.Find("input[aria-label='Chart contrast']").Input("80");
        await Assert.That(cut.FindAll(".chart-filter-limit")).IsEmpty();
    }

    private static IRenderedComponent<ChartsSection> RenderThemes(Bunit.BunitContext ctx, ChartThemeChoice theme, bool night,
        EventCallback<ChartThemeChoice> onTheme = default)
    {
        var cut = ctx.Render<ChartsSection>(p => p
            .Add(x => x.Charts, [Chart("a", "A")])
            .Add(x => x.Enabled, [])
            .Add(x => x.Theme, theme)
            .Add(x => x.NightMode, night)
            .Add(x => x.OnTheme, onTheme));
        cut.Find(".section-toggle").Click();
        return cut;
    }

    [Test]
    public async Task The_Chart_Theme_Is_Chosen_Among_Four_And_The_Stored_One_Is_Checked()
    {
        using var ctx = new Bunit.BunitContext();
        var chosen = new List<ChartThemeChoice>();
        var cut = RenderThemes(ctx, ChartThemeChoice.Light, night: false,
            EventCallback.Factory.Create<ChartThemeChoice>(this, chosen.Add));

        var group = cut.Find("[role=radiogroup][aria-label='Chart theme']");
        var radios = group.QuerySelectorAll("input[type=radio][name=chart-theme]");
        await Assert.That(radios.Select(r => (group.QuerySelector($"label[for='{r.Id}']")!.TextContent, r.HasAttribute("checked"))))
            .IsEquivalentTo(
            [("Same as app", false), ("Dark", false), ("Light", true), ("High contrast", false)],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(cut.FindAll(".chart-theme-night")).IsEmpty();

        cut.FindAll("input[type=radio]")[3].Change("on");
        await Assert.That(chosen).IsEquivalentTo([ChartThemeChoice.HighContrast]);
    }

    [Test]
    public async Task With_No_Chart_Listed_The_Theme_And_Show_All_Stay()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<ChartsSection>(p => p.Add(x => x.Charts, []).Add(x => x.Enabled, []));
        cut.Find(".section-toggle").Click();

        await Assert.That(cut.FindAll("input[name=chart-theme]").Count).IsEqualTo(4);
        await Assert.That(cut.Find(".section-header-toggle").TextContent).Contains("Show all");
        await Assert.That(cut.FindAll(".chart-item")).IsEmpty();
    }

    [Test]
    public async Task At_Night_It_Says_That_The_Choice_Returns()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderThemes(ctx, ChartThemeChoice.Dark, night: true);

        await Assert.That(cut.Find(".chart-theme-night").TextContent).Contains("Your choice returns");
    }
}
