using Bunit;
using Microsoft.AspNetCore.Components.Web;
using OnaPlotter.Components.Map.Layers;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Targeted bUnit tests for the row-class helper and the star prefix
/// on buddy vessels. These are the exact things that cost us time in
/// earlier reviews (false buddy matches, wrong danger class).
/// </summary>
public class VesselsSectionTests
{
    private static VesselListEntry V(
        string ctx, string name, string? mmsi = null,
        double? cpa = null, double? tcpa = null, bool buddy = false,
        string? colregsLabel = null, Colregs.Role colregsRole = Colregs.Role.None,
        double? loa = null, double? beam = null,
        double? distNm = null, Cpa.Threat threat = Cpa.Threat.None) =>
        new(Context: ctx, DisplayName: name, Mmsi: mmsi,
            CpaNm: cpa, TcpaMin: tcpa, DistanceNm: distNm, Bearing: null,
            SogKn: null, IsBuddy: buddy,
            ColregsLabel: colregsLabel, ColregsRole: colregsRole,
            LengthOverallMeters: loa, BeamMeters: beam, Threat: threat);

    // Sections start collapsed and stay that way until the helm taps
    // the header. Earlier we auto-expanded on any danger / warn CPA,
    // but that meant the panel opened itself mid-edit every time a
    // distant ferry's TCPA dipped below the threshold; alarms +
    // banner stack already surface the threat. Tests unconditionally
    // click-to-expand now.
    private static void Expand(IRenderedComponent<VesselsSection> cut)
    {
        if (cut.FindAll(".vessel-row").Count == 0)
            cut.Find(".section-toggle").Click();
    }

    [Test]
    public async Task DangerClass_FollowsTheAlarmBand()
    {
        // The row colour is the chart chip's band, not a list-only
        // threshold, so list, chip and banner agree.
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<VesselsSection>(p => p
            .Vessels(V("c1", "Near", cpa: 0.3, tcpa: 5, threat: Cpa.Threat.Alarm)));
        Expand(cut);

        await Assert.That(cut.Markup).Contains("vessel-danger");
        await Assert.That(cut.Markup).DoesNotContain("vessel-warn");
    }

    [Test]
    public async Task WarnClass_FollowsTheWarningBand()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<VesselsSection>(p => p
            .Vessels(V("c1", "Nearish", cpa: 0.8, tcpa: 15, threat: Cpa.Threat.Warn)));
        Expand(cut);

        await Assert.That(cut.Markup).Contains("vessel-warn");
    }

    [Test]
    public async Task Safe_Vessel_HasNeitherDangerNorWarn()
    {
        // Close figures alone don't colour a row: a boat passing 0.1 nm
        // astern is no threat.
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<VesselsSection>(p => p
            .Vessels(V("c1", "Safe", cpa: 0.1, tcpa: 3)));
        Expand(cut);

        await Assert.That(cut.Markup).DoesNotContain("vessel-danger");
        await Assert.That(cut.Markup).DoesNotContain("vessel-warn");
    }

    [Test]
    public async Task Buddy_Shows_StarPrefix()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<VesselsSection>(p => p
            .Vessels(V("c1", "Morning Star", buddy: true)));
        Expand(cut);

        // U+2605 is the black star used as the buddy glyph.
        await Assert.That(cut.Markup).Contains("\u2605 Morning Star");
    }

    [Test]
    [Arguments(Colregs.Role.GiveWay, "Give way", "colregs-giveway")]
    [Arguments(Colregs.Role.StandOn, "Stand on", "colregs-standon")]
    public async Task ColregsRow_SaysTheDuty_InItsColour(Colregs.Role role, string text, string css)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<VesselsSection>(p => p.Vessels(V("c1", "Ship", colregsLabel: "Crossing (S)", colregsRole: role)));
        Expand(cut);

        await Assert.That(cut.Find(".vessel-colregs").TextContent).Contains("Crossing (S)");
        await Assert.That(cut.Find("." + css).TextContent).Contains(text);
    }

    [Test]
    public async Task StaysCollapsed_UntilHelmToggles_EvenWithDangerVessel()
    {
        // No auto-expand-on-threat: the Vessels section stays
        // collapsed regardless of CPA/TCPA until the helm taps the
        // header. Threats surface via alarms + the
        // banner stack, not by opening random panel sections during
        // unrelated edit flows.
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<VesselsSection>(p => p
            .Vessels(V("c1", "Near", cpa: 0.2, tcpa: 4, threat: Cpa.Threat.Alarm)));
        await Assert.That(cut.FindAll(".vessel-row").Count).IsEqualTo(0);

        cut.Find(".section-toggle").Click();
        await Assert.That(cut.FindAll(".vessel-row").Count).IsEqualTo(1);
        await Assert.That(cut.Markup).Contains("vessel-danger");
    }

    [Test]
    public async Task StaysCollapsed_When_NoDangerOrWarn()
    {
        // Default-collapsed applies regardless of CPA; routine fleet
        // view stays compact just like threat view does.
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<VesselsSection>(p => p
            .Vessels(V("c1", "Safe", cpa: 3.0, tcpa: 30)));
        await Assert.That(cut.FindAll(".vessel-row").Count).IsEqualTo(0);
    }

    // null is a tap; a row is a role="button", so Enter and Space tap it too.
    [Test]
    [Arguments(null, true)]
    [Arguments("Enter", true)]
    [Arguments(" ", true)]
    [Arguments("a", false)]
    public async Task ARow_FocusesTheVessel_ByTapOrKey(string? key, bool focuses)
    {
        using var ctx = new Bunit.BunitContext();
        var focused = new List<string>();
        var cut = ctx.Render<VesselsSection>(p => p
            .Vessels(V("vessels.ctx1", "Foo"))
            .Add(x => x.OnFocus, focused.Add));
        Expand(cut);

        if (key is null) cut.Find(".vessel-row").Click();
        else cut.Find(".vessel-row").KeyDown(new KeyboardEventArgs { Key = key });

        await Assert.That(focused).IsEquivalentTo(focuses ? ["vessels.ctx1"] : Array.Empty<string>());
    }

    [Test]
    [Arguments(32.5, 6.2, " · 32.5 × 6.2 m")]
    [Arguments(null, null, "")]
    public async Task TheDimensions_EndTheRowsFigures(double? loa, double? beam, string chip)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<VesselsSection>(p => p.Vessels(V("c1", "Ship", loa: loa, beam: beam)));
        Expand(cut);

        await Assert.That(cut.Find(".chart-desc").TextContent.Trim()).IsEqualTo(chip.Trim());
    }

    [Test]
    public async Task DistanceRow_BearingCarriesItsReference()
    {
        using var ctx = new Bunit.BunitContext();
        var entry = V("c1", "Far", distNm: 2.0) with
        {
            Bearing = new DirectionReading(350 * Math.PI / 180, NorthReference.Magnetic),
        };
        var cut = ctx.Render<VesselsSection>(p => p.Vessels(entry));
        Expand(cut);

        await Assert.That(cut.Markup).Contains("2.0 nm 350°<span class=\"\">M</span>");
    }

    [Test]
    public async Task InMiles_EveryFigureOfARowIs()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.ShowIn(UnitSystem.ImperialUs);
        var cut = ctx.Render<VesselsSection>(p => p.Vessels(
            V("c1", "Near", cpa: 0.25, tcpa: 5, loa: 10, beam: 3) with { SogKn = 10 },
            V("c2", "Far", distNm: 2, loa: 20)));
        Expand(cut);
        await Assert.That(cut.Markup).Contains("CPA 0.29 mi");
        await Assert.That(cut.Markup).Contains("11.5 mph");
        await Assert.That(cut.Markup).Contains("32.8 × 9.8 ft");
        await Assert.That(cut.Markup).Contains("2.3 mi");
        await Assert.That(cut.Markup).Contains("L 65.6 ft");
    }

    [Test]
    public async Task Collapsed_TheHeaderCounts_AndTheListIsNotAskedFor()
    {
        using var ctx = new Bunit.BunitContext();
        int asked = 0;
        var cut = ctx.Render<VesselsSection>(p => p
            .Add(x => x.Vessels, () => { asked++; return []; })
            .Add(x => x.VesselCount, 12));

        cut.Render(p => p.Add(x => x.VesselCount, 13));

        await Assert.That(cut.Find(".section-count").TextContent).IsEqualTo("13");
        await Assert.That(asked).IsEqualTo(0);
    }

    [Test]
    public async Task Open_RowsAreDrawnAgain_OnlyForANewList()
    {
        using var ctx = new Bunit.BunitContext();
        IReadOnlyList<VesselListEntry> list = [V("c1", "First")];
        var cut = ctx.Render<VesselsSection>(p => p
            .Add(x => x.Vessels, () => list)
            .Add(x => x.VesselCount, 1));
        Expand(cut);
        int drawn = cut.RenderCount;

        cut.Render(p => p.Add(x => x.VesselCount, 1));
        await Assert.That(cut.RenderCount).IsEqualTo(drawn);

        list = [V("c1", "Second")];
        cut.Render(p => p.Add(x => x.VesselCount, 1));
        await Assert.That(cut.Find(".chart-name").TextContent).IsEqualTo("Second");
    }

    [Test]
    public async Task Open_OtherUnits_DrawTheRowsAgain()
    {
        using var ctx = new Bunit.BunitContext();
        var units = ctx.ShowIn(UnitSystem.NauticalMetric);
        var cut = ctx.Render<VesselsSection>(p => p.Vessels(V("c1", "Far", distNm: 2)));
        Expand(cut);

        await cut.InvokeAsync(() => units.Set(UnitSystem.Metric));

        await Assert.That(cut.Find(".chart-desc").TextContent).Contains("3.7 km");
    }
}

file static class VesselListParameters
{
    public static ComponentParameterCollectionBuilder<VesselsSection> Vessels(
        this ComponentParameterCollectionBuilder<VesselsSection> parameters, params VesselListEntry[] list) =>
        parameters.Add(x => x.Vessels, () => list).Add(x => x.VesselCount, list.Length);
}
