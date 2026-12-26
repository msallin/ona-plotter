using Bunit;
using Microsoft.AspNetCore.Components;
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
        string? colregsLabel = null, string? colregsRole = null,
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
            .Add(x => x.Vessels, new[] { V("c1", "Near", cpa: 0.3, tcpa: 5, threat: Cpa.Threat.Alarm) }));
        Expand(cut);

        await Assert.That(cut.Markup).Contains("vessel-danger");
        await Assert.That(cut.Markup).DoesNotContain("vessel-warn");
    }

    [Test]
    public async Task WarnClass_FollowsTheWarningBand()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<VesselsSection>(p => p
            .Add(x => x.Vessels, new[] { V("c1", "Nearish", cpa: 0.8, tcpa: 15, threat: Cpa.Threat.Warn) }));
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
            .Add(x => x.Vessels, new[] { V("c1", "Safe", cpa: 0.1, tcpa: 3) }));
        Expand(cut);

        await Assert.That(cut.Markup).DoesNotContain("vessel-danger");
        await Assert.That(cut.Markup).DoesNotContain("vessel-warn");
    }

    [Test]
    public async Task Buddy_Shows_StarPrefix()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<VesselsSection>(p => p
            .Add(x => x.Vessels, new[] { V("c1", "Morning Star", buddy: true) }));
        Expand(cut);

        // U+2605 is the black star used as the buddy glyph.
        await Assert.That(cut.Markup).Contains("\u2605 Morning Star");
    }

    [Test]
    public async Task ColregsRow_Shows_GiveWay_WithDangerColor()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<VesselsSection>(p => p
            .Add(x => x.Vessels, new[] {
                V("c1", "Ship", colregsLabel: "Crossing (S)", colregsRole: "Give way")
            }));
        Expand(cut);

        await Assert.That(cut.Markup).Contains("Crossing (S)");
        await Assert.That(cut.Markup).Contains("Give way");
        await Assert.That(cut.Markup).Contains("colregs-giveway");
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
            .Add(x => x.Vessels, new[] { V("c1", "Near", cpa: 0.2, tcpa: 4, threat: Cpa.Threat.Alarm) }));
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
            .Add(x => x.Vessels, new[] { V("c1", "Safe", cpa: 3.0, tcpa: 30) }));
        await Assert.That(cut.FindAll(".vessel-row").Count).IsEqualTo(0);
    }

    [Test]
    public async Task OnFocus_Fires_WithVesselContext_OnRowClick()
    {
        using var ctx = new Bunit.BunitContext();
        string? focused = null;
        var cut = ctx.Render<VesselsSection>(p => p
            .Add(x => x.Vessels, new[] { V("vessels.ctx1", "Foo") })
            .Add(x => x.OnFocus, EventCallback.Factory.Create<string>(this, s => focused = s)));
        Expand(cut);

        cut.Find(".vessel-row").Click();

        await Assert.That(focused).IsEqualTo("vessels.ctx1");
    }

    // --- LOA / Beam dimension chip ------------------------------------
    //
    // The row appends a single dot-separated dimensions segment to the
    // existing distance / SOG line. Four branches matter:
    //   1. LOA + Beam present    -> "32.5 × 6.2 m"
    //   2. LOA only              -> "L 32.5 m"
    //   3. Beam only             -> "B 6.2 m"
    //   4. Neither               -> no dimensions span at all
    // All four are exercised below. Reaching the fallback branch is
    // important because most class-B targets never broadcast Type 24 -
    // a regression that defaulted those to "0.0 × 0.0 m" would render
    // a misleading chip on the most common harbour traffic.

    [Test]
    public async Task Dimensions_Both_Render_As_Joined_Chip()
    {
        // Helm is looking at a class-A target with full static; the
        // "32.5 × 6.2 m" chip lets them eyeball the size without
        // opening the popup.
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<VesselsSection>(p => p
            .Add(x => x.Vessels, new[] {
                V("c1", "Big Ship", distNm: 1.0, loa: 32.5, beam: 6.2)
            }));
        Expand(cut);

        await Assert.That(cut.Markup).Contains("32.5 × 6.2 m");  // U+00D7 = ×
        // None of the single-axis fallback prefixes should appear when
        // both dimensions are present - otherwise the row renders both
        // the joined chip AND a stray "L"/"B" segment.
        await Assert.That(cut.Markup).DoesNotContain("L 32.5 m");
        await Assert.That(cut.Markup).DoesNotContain("B 6.2 m");
    }

    /// <summary>AIS sends each dimension on its own; the letter says which one is
    /// shown.</summary>
    [Test]
    [Arguments("Long Boat", 32.5, null, "L 32.5 m")]
    [Arguments("Wide Boat", null, 6.2, "B 6.2 m")]
    public async Task Dimensions_OnlyOneKnown_IsNamedInTheChip(string name, double? loa, double? beam, string chip)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<VesselsSection>(p => p
            .Add(x => x.Vessels, new[] {
                V("c1", name, distNm: 1.0, loa: loa, beam: beam)
            }));
        Expand(cut);

        await Assert.That(cut.Markup).Contains(chip);
        await Assert.That(cut.Markup).DoesNotContain("×");
    }

    [Test]
    public async Task Dimensions_NeitherSet_RendersNoChip()
    {
        // The common case for class-B traffic: never broadcast Type 24,
        // so both LOA and beam stay null. The dimensions segment must
        // be entirely absent - no "0.0 m", no "L  m", no separator dot
        // adding visual noise to the row.
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<VesselsSection>(p => p
            .Add(x => x.Vessels, new[] {
                V("c1", "Small Boat", distNm: 1.0, loa: null, beam: null)
            }));
        Expand(cut);

        // None of the dimension markers should leak through.
        await Assert.That(cut.Markup).DoesNotContain("×");
        await Assert.That(cut.Markup).DoesNotContain("L 0");
        await Assert.That(cut.Markup).DoesNotContain("B 0");
        // " m" alone is too generic (the SOG segment uses " kn"; no
        // " m" appears anywhere else on the row when dimensions are
        // absent), so its absence is a sharper sentinel for the chip.
        await Assert.That(cut.Markup).DoesNotContain(" m</span>");
    }

    [Test]
    public async Task DistanceRow_BearingCarriesItsReference()
    {
        using var ctx = new Bunit.BunitContext();
        var entry = V("c1", "Far", distNm: 2.0) with
        {
            Bearing = new DirectionReading(350 * Math.PI / 180, NorthReference.Magnetic),
        };
        var cut = ctx.Render<VesselsSection>(p => p.Add(x => x.Vessels, new[] { entry }));
        Expand(cut);

        await Assert.That(cut.Markup).Contains("2.0 nm 350°<span class=\"\">M</span>");
    }

    [Test]
    public async Task InMiles_EveryFigureOfARowIs()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.ShowIn(UnitSystem.ImperialUs);
        var cut = ctx.Render<VesselsSection>(p => p.Add(x => x.Vessels, new[]
        {
            V("c1", "Near", cpa: 0.25, tcpa: 5, loa: 10, beam: 3) with { SogKn = 10 },
            V("c2", "Far", distNm: 2, loa: 20),
        }));
        Expand(cut);
        await Assert.That(cut.Markup).Contains("CPA 0.29 mi");
        await Assert.That(cut.Markup).Contains("11.5 mph");
        await Assert.That(cut.Markup).Contains("32.8 × 9.8 ft");
        await Assert.That(cut.Markup).Contains("2.3 mi");
        await Assert.That(cut.Markup).Contains("L 65.6 ft");
    }
}
