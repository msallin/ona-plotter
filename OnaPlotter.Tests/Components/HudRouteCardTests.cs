using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Map.Hud;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Component tests for HudRouteCard. The card is separate from
/// MapHud so only route-related changes re-render it; these tests
/// pin the snapshot-equality contract and make sure
/// the rendered markup still covers the field matrix (visible vs
/// hidden, WP progress on vs off, route total row appearing only
/// when the server supplies the fields).
/// </summary>
public class HudRouteCardTests
{
    private static HudRouteCard.RouteHudSnapshot Snap(
        bool visible = true,
        string? name = "Night Leg",
        int? pointIndex = null,
        int? pointTotal = null,
        double radius = 50,
        double? distance = 1500,
        double? bearing = 1.57,
        double? vmg = 3.5,
        double? ttg = 1200,
        double? xte = null,
        double? routeDist = null,
        double? routeTtg = null) =>
        new(visible, name, pointIndex, pointTotal, radius, distance, bearing, vmg, ttg, xte, routeDist, routeTtg);

    [Test]
    public async Task NotVisible_RendersNothing()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var cut = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap(visible: false)));
        await Assert.That(cut.FindAll(".route-panel").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Visible_RendersDtwBrgAlways()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var cut = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap()));
        await Assert.That(cut.Markup).Contains("DTW");
        await Assert.That(cut.Markup).Contains("BRG");
    }

    [Test]
    public async Task WpProgress_Shown_InBigHud_WhenBothIndexAndTotalPresent()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var cut = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap(pointIndex: 2, pointTotal: 7))
            .Add(x => x.BigHud, true));
        // pointIndex is 0-based from SK so the label shows idx+1. Only
        // shown in Big HUD; small HUD drops the chip to free
        // horizontal real estate on landscape iPad.
        await Assert.That(cut.Markup).Contains("WP 3 of 7");
    }

    [Test]
    public async Task WpProgress_Hidden_InSmallHud_EvenWhenIndexAndTotalPresent()
    {
        // Small HUD (BigHud=false, the default) drops the WP chip.
        // The prev/next step buttons are still rendered so the helm
        // can advance / step back without going to Big HUD first.
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var cut = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap(pointIndex: 2, pointTotal: 7)));
        await Assert.That(cut.Markup).DoesNotContain("WP 3 of 7");
        // Prev/next buttons still present.
        await Assert.That(cut.Markup).Contains("aria-label=\"Previous waypoint\"");
        await Assert.That(cut.Markup).Contains("aria-label=\"Next waypoint\"");
    }

    [Test]
    public async Task WpProgress_HiddenWhenOnlyOneFieldPresent()
    {
        // Degrades cleanly on older SK servers that publish pointTotal
        // but not pointIndex, or vice versa. Don't render half-info.
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var cut = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap(pointIndex: 1, pointTotal: null))
            .Add(x => x.BigHud, true));
        await Assert.That(cut.Markup).DoesNotContain("WP");
    }

    [Test]
    public async Task RouteTotalRow_ShownWhenEitherFieldPresent()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var cut = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap(routeDist: 15_000, routeTtg: null)));
        await Assert.That(cut.Markup).Contains("Route total");
    }

    [Test]
    public async Task RouteTotalLabel_Carries_Long_And_Short_Forms()
    {
        // app.css shows "Route total" on wide maps and "Total" on a compact
        // one, where the footer must keep one line with an overnight ETA.
        // Both sit inside the one label span, so the footer keeps three items.
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var cut = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap(routeDist: 15_000, routeTtg: 93_600)));
        var label = cut.Find(".route-total-row > .route-total-label");
        await Assert.That(label.QuerySelector(".route-total-label-long")!.TextContent).IsEqualTo("Route total");
        await Assert.That(label.QuerySelector(".route-total-label-short")!.TextContent).IsEqualTo("Total");
        await Assert.That(cut.FindAll(".route-total-row > span").Count).IsEqualTo(3);
    }

    [Test]
    public async Task NoArrivalCircleHint_ShownWhenRadiusIsZero()
    {
        // Radius=0 means the SK server has not published
        // navigation.course.arrivalCircle for this leg. Hint
        // surfaces the missing-data state so the helm doesn't
        // wonder why the chart has no ring.
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var cut = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap(radius: 0)));
        await Assert.That(cut.Markup).Contains("No arrival circle published");
    }

    [Test]
    public async Task NoArrivalCircleHint_HiddenWhenRadiusPositive()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var cut = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap(radius: 50)));
        await Assert.That(cut.Markup).DoesNotContain("No arrival circle published");
    }

    [Test]
    public async Task Snapshot_EqualityIsMemberwise()
    {
        // The whole point of the record-struct snapshot is that two
        // equal snapshots compare equal and Blazor skips re-render.
        // Pin that equality is structural, not reference.
        var a = Snap();
        var b = Snap();
        await Assert.That(a).IsEqualTo(b);
    }

    [Test]
    public async Task Snapshot_FieldChange_NotEqual()
    {
        var a = Snap(distance: 1500);
        var b = Snap(distance: 1400);
        await Assert.That(a).IsNotEqualTo(b);
    }

    [Test]
    public async Task Metrics_Render_On_Horizontal_Row()
    {
        // The card is a single horizontal flex row (DTW / BRG / XTE /
        // VMG / TTG / ETA) rather than a grid in markup, so it eats
        // landscape width instead of helm-screen height; the compact
        // 2x2 arrangement is CSS on the same row. Pin the markup class
        // so a drift to a markup grid breaks this test.
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var cut = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap()));
        await Assert.That(cut.FindAll(".route-info-row").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".route-info-grid").Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Xte_Rendered_In_Small_And_Big_Hud(bool bigHud)
    {
        // XTE is the number that says whether the boat is on the leg
        // line; both layouts show it whenever the server publishes it.
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var with = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap(xte: 296))
            .Add(x => x.BigHud, bigHud));
        var without = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap(xte: null))
            .Add(x => x.BigHud, bigHud));

        var labels = with.FindAll(".route-info-item .hud-label").Select(e => e.TextContent.Trim()).ToList();
        await Assert.That(labels).Contains("XTE");
        await Assert.That(without.FindAll(".route-info-item .hud-label").Select(e => e.TextContent.Trim()))
            .DoesNotContain("XTE");
    }

    [Test]
    [Arguments(296.0, "296", "STBD", "xte-danger")]
    [Arguments(-60.0, "60", "PORT", "xte-warn")]
    public async Task Xte_Value_Has_Dimmed_Unit_And_Side(double xte, string magnitude, string side, string cls)
    {
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var cut = ctx.Render<HudRouteCard>(p => p.Add(x => x.Snapshot, Snap(xte: xte)));
        var value = cut.FindAll(".route-info-item").Single(i => i.QuerySelector(".hud-label")!.TextContent == "XTE")
            .QuerySelector(".hud-value")!;
        await Assert.That(value.FirstChild!.TextContent).IsEqualTo(magnitude);
        await Assert.That(value.QuerySelectorAll(".hud-unit").Select(u => u.TextContent).ToArray())
            .IsEquivalentTo(new[] { "m", side });
        await Assert.That(value.ClassList.Contains(cls)).IsTrue();
    }

    [Test]
    public async Task Xte_NonFinite_Reads_Dashes_Without_Unit_Spans()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var cut = ctx.Render<HudRouteCard>(p => p.Add(x => x.Snapshot, Snap(xte: double.NaN)));
        var value = cut.FindAll(".route-info-item").Single(i => i.QuerySelector(".hud-label")!.TextContent == "XTE")
            .QuerySelector(".hud-value")!;
        await Assert.That(value.TextContent).IsEqualTo("--");
        await Assert.That(value.QuerySelectorAll(".hud-unit").Length).IsEqualTo(0);
    }

    [Test]
    public async Task Xte_Zero_Has_No_Side()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var cut = ctx.Render<HudRouteCard>(p => p.Add(x => x.Snapshot, Snap(xte: 0)));
        var value = cut.FindAll(".route-info-item").Single(i => i.QuerySelector(".hud-label")!.TextContent == "XTE")
            .QuerySelector(".hud-value")!;
        await Assert.That(value.QuerySelectorAll(".hud-unit").Select(u => u.TextContent).ToArray())
            .IsEquivalentTo(new[] { "m" });
    }

    [Test]
    public async Task Stop_Button_Is_Not_Rendered_On_Card()
    {
        // Stop Navigation lives on the control bar (MapControls) now,
        // not on the HUD card. Guard against a re-introduction that
        // would eat vertical space on the helm screen.
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var cut = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap()));
        await Assert.That(cut.FindAll(".route-stop-btn").Count).IsEqualTo(0);
        await Assert.That(cut.Markup).DoesNotContain("Stop Navigation");
    }

    [Test]
    public async Task NextWpForecast_ShownInBigHudOnly()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var snap = Snap() with { NextWpForecast = "Next WP 14:20 \u00b7 14 kn 230° g20 \u00b7 1.2 m" };

        var big = ctx.Render<HudRouteCard>(p => p.Add(x => x.Snapshot, snap).Add(x => x.BigHud, true));
        var small = ctx.Render<HudRouteCard>(p => p.Add(x => x.Snapshot, snap));
        var none = ctx.Render<HudRouteCard>(p => p.Add(x => x.Snapshot, Snap()).Add(x => x.BigHud, true));

        await Assert.That(big.Find(".route-wx-row").TextContent).IsEqualTo("Next WP 14:20 \u00b7 14 kn 230° g20 \u00b7 1.2 m");
        await Assert.That(small.FindAll(".route-wx-row").Count).IsEqualTo(0);
        await Assert.That(none.FindAll(".route-wx-row").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Bearing_HelmOnMagnetic_ReadsMagneticWithM()
    {
        // BRG to the waypoint is published true (calcValues.bearingTrue);
        // 1.57 rad (90°T) with 10° east variation reads 80°M.
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var shown = OnaPlotter.Utilities.Directions.ShownReference(true, 10 * Math.PI / 180);
        var cut = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap() with { Shown = shown }));
        await Assert.That(cut.Markup).Contains("80°<span class=\"hud-unit\">M</span>");
    }

    [Test]
    public async Task Bearing_NoVariation_ReadsTrueWithT()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton(TimeProvider.System);
        var shown = OnaPlotter.Utilities.Directions.ShownReference(true, null);
        var cut = ctx.Render<HudRouteCard>(p => p
            .Add(x => x.Snapshot, Snap() with { Shown = shown }));
        await Assert.That(cut.Markup).Contains("90°<span class=\"hud-unit\">T</span>");
    }
}
