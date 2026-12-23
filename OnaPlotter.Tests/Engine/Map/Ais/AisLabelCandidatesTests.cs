using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Ais;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.Map.Ais.AisPayloads;

namespace OnaPlotter.Tests.Engine.Map.Ais;

/// <summary>
/// <see cref="AisLabelCandidates"/>: the name-label gates of
/// <c>aisLayer.js</c> <c>renderLabel</c>, the CPA chip of
/// <c>renderCpaOverlay</c> (its placement hysteresis ports the
/// <c>cpaChipCompact</c> cases of <c>aisLayer.test.js</c>), the
/// priorities the placer ranks by, and the keys and versions it relies
/// on.
/// </summary>
public class AisLabelCandidatesTests
{
    private static readonly AisLabelView Open = new(HarborMode: false, LabelsVisible: true, Zoom: 14);

    private static (AisScene Scene, AisLabelCandidates Labels) Build(params AisVesselPayload[] vessels)
    {
        var scene = NewScene();
        if (scene.Apply(Full(1, vessels)) != AisUpdateResult.Accepted) throw new InvalidOperationException();
        return (scene, new AisLabelCandidates(scene));
    }

    private static LabelCandidate[] Candidates(AisLabelCandidates labels, in AisLabelView view)
    {
        labels.Rebuild(in view);
        return labels.LabelCandidates.ToArray();
    }

    private static LabelCandidate[] Of(LabelCandidate[] all, AisLabelKind kind) =>
        [.. all.Where(c => (c.Key & 3) == (long)kind)];

    // --- beacons -----------------------------------------------------------

    [Test]
    [Arguments("SART")]
    [Arguments("MOB")]
    [Arguments("EPIRB")]
    public async Task IsBeacon_IsTheClassificationTheNameFollows_WithItsCategory(string category)
    {
        var (scene, labels) = Build(Vessel(A, identity: Identity("Raft", sart: category)), Vessel(B, identity: Identity("Alma")));

        // Before and after a rebuild: one classification, cached per identity.
        await Assert.That(labels.IsBeacon(SlotOf(scene, A), out var a) && a == category).IsTrue();
        labels.Rebuild(Open);
        await Assert.That(labels.IsBeacon(SlotOf(scene, A), out var again) && again == category).IsTrue();
        await Assert.That(labels.IsBeacon(SlotOf(scene, B), out var b) || b is not null).IsFalse();
        // A new vessel in the slot is classified afresh.
        scene.Apply(Full(2, Vessel(B, identity: Identity("Alma"))));
        scene.Apply(Delta(3, 2, [Vessel(C, identity: Identity("Bodil"))]));
        await Assert.That(labels.IsBeacon(SlotOf(scene, C), out var c) || c is not null).IsFalse();
        await Assert.That(() => labels.IsBeacon(99, out _)).Throws<ArgumentOutOfRangeException>();
    }

    // --- name labels -------------------------------------------------------

    [Test]
    public async Task Name_SitsRightOfTheIconAtTheVessel()
    {
        var (scene, labels) = Build(Vessel(A, lat: 54.3, lon: 10.2, identity: Identity("Freya")));
        var all = Candidates(labels, Open);
        await Assert.That(all.Length).IsEqualTo(1);
        var c = all[0];
        await Assert.That(c.Text).IsEqualTo("Freya");
        await Assert.That(c.Anchor).IsEqualTo(scene.Positions[0]);
        await Assert.That(c.OffsetXPx).IsEqualTo(AisSymbols.AisIconPx / 2 + AisLabelCandidates.NameGapPx);
        await Assert.That(c.OffsetYPx).IsEqualTo(0f);
        await Assert.That(c.Align).IsEqualTo(LabelAlign.Right);
        await Assert.That(c.Priority).IsEqualTo(LabelPriority.NamedVessel);
        await Assert.That(c.Look).IsEqualTo(LabelLook.Name);
        await Assert.That(c.SymbolSizePx).IsEqualTo(AisSymbols.AisIconPx);
    }

    [Test]
    [Arguments(false, null, false, 28f)]
    [Arguments(true, null, false, 26f)]
    [Arguments(false, "SART", false, 44f)]
    [Arguments(true, "MOB", false, 44f)]
    [Arguments(false, null, true, 44.8f)]
    [Arguments(true, null, true, 44.8f)]
    public async Task Name_CarriesItsMarkersSize(bool radar, string? sart, bool pulse, float expected)
    {
        // The icon (chevron 28, radar triangle 26, beacon bullseye 44), or
        // the CPA-alarm pulse ring at its widest (14 px x 3.2) when larger.
        var (_, labels) = Build(Vessel(A, identity: Identity(sart: sart, radar: radar)) with { Pulse = pulse });
        var name = Of(Candidates(labels, Open), AisLabelKind.Name).Single();
        await Assert.That(name.SymbolSizePx).IsEqualTo(expected);
    }

    [Test]
    [Arguments(false, null, 18f)]
    [Arguments(true, null, 17f)]
    [Arguments(true, "SART", 26f)]
    [Arguments(false, "MOB", 26f)]
    public async Task Name_OffsetFollowsTheIcon(bool radar, string? sart, float expected)
    {
        // Chevron 28 px, radar triangle 26 px, SART bullseye 44 px, plus
        // the 4 px gap; the bullseye wins over the radar triangle.
        var (_, labels) = Build(Vessel(A, identity: Identity(sart: sart, radar: radar)));
        await Assert.That(Candidates(labels, Open)[0].OffsetXPx).IsEqualTo(expected);
    }

    public static IEnumerable<Func<(AisVesselPayload Vessel, AisLabelView View)>> HiddenNames()
    {
        var v = Vessel(A, identity: Identity());
        yield return () => (v, Open with { HarborMode = true });
        yield return () => (v, Open with { LabelsVisible = false });
        yield return () => (v, Open with { Zoom = 11.99 });
        yield return () => (v, Open with { Zoom = double.MinValue });
        yield return () => (v with { Label = AisLabel.Hidden }, Open);
        yield return () => (v with { Static = Identity() with { DisplayName = null } }, Open);
        yield return () => (v with { Static = Identity() with { DisplayName = "" } }, Open);
    }

    [Test]
    [MethodDataSource(nameof(HiddenNames))]
    public async Task Name_IsHiddenByEachGate(AisVesselPayload vessel, AisLabelView view)
    {
        var (_, labels) = Build(vessel);
        await Assert.That(Candidates(labels, view)).IsEmpty();
    }

    public enum ChartGate { Harbour, LabelsOff, Zoom11, All }

    private static AisLabelView Closed(ChartGate gate) => gate switch
    {
        ChartGate.Harbour => Open with { HarborMode = true },
        ChartGate.LabelsOff => Open with { LabelsVisible = false },
        ChartGate.Zoom11 => Open with { Zoom = 11 },
        ChartGate.All => new AisLabelView(HarborMode: true, LabelsVisible: false, Zoom: 11),
        _ => throw new ArgumentOutOfRangeException(nameof(gate), gate, null),
    };

    [Test]
    [Arguments(ChartGate.Harbour, "SART")]
    [Arguments(ChartGate.Harbour, "MOB")]
    [Arguments(ChartGate.Harbour, "EPIRB")]
    [Arguments(ChartGate.LabelsOff, "SART")]
    [Arguments(ChartGate.LabelsOff, "MOB")]
    [Arguments(ChartGate.LabelsOff, "EPIRB")]
    [Arguments(ChartGate.Zoom11, "SART")]
    [Arguments(ChartGate.Zoom11, "MOB")]
    [Arguments(ChartGate.Zoom11, "EPIRB")]
    [Arguments(ChartGate.All, "MOB")]
    public async Task Name_OfADistressBeacon_PassesEveryChartWideGate(ChartGate gate, string category)
    {
        // Helm decision: the helm must always be able to read which beacon
        // is transmitting, in harbour mode, with labels off and zoomed
        // out. The ordinary vessel beside it keeps the gates.
        var (_, labels) = Build(
            Vessel(A, identity: Identity($"{category} 1", sart: category)),
            Vessel(B, identity: Identity("Bodil")));
        var names = Of(Candidates(labels, Closed(gate)), AisLabelKind.Name);
        await Assert.That(names.Length).IsEqualTo(1);
        await Assert.That(names[0].Text).IsEqualTo($"{category} 1");
        await Assert.That(names[0].Priority).IsEqualTo(LabelPriority.Distress);
        await Assert.That(labels.TryResolve(names[0].Key, out int slot, out _) && slot == 0).IsTrue();
    }

    [Test]
    public async Task Name_OfADistressBeacon_IgnoresTheSendersVisibility()
    {
        // For a beacon the sender's flag only says whether it has a name;
        // the name is always shown.
        var (_, labels) = Build(Vessel(A, identity: Identity("SART 1", sart: "SART")) with { Label = AisLabel.Hidden });
        var name = Of(Candidates(labels, Closed(ChartGate.All)), AisLabelKind.Name).Single();
        await Assert.That(name.Text).IsEqualTo("SART 1");
        await Assert.That(name.Priority).IsEqualTo(LabelPriority.Distress);
    }

    [Test]
    [Arguments("SART", null, "SART")]
    [Arguments("MOB", null, "AIS-MOB")]
    [Arguments("EPIRB", "", "EPIRB")]
    [Arguments("MOB", "", "AIS-MOB")]
    public async Task Name_OfANamelessBeacon_IsItsCategory(string category, string? displayName, string expected)
    {
        // Defence in depth: a beacon with no name still says what it is.
        var identity = Identity(sart: category) with { DisplayName = displayName };
        var (_, labels) = Build(Vessel(A, identity: identity) with { Label = AisLabel.Hidden });
        var name = Of(Candidates(labels, Closed(ChartGate.All)), AisLabelKind.Name).Single();
        await Assert.That(name.Text).IsEqualTo(expected);
        await Assert.That(name.Priority).IsEqualTo(LabelPriority.Distress);
        await Assert.That(name.SymbolSizePx).IsEqualTo(AisSymbols.BeaconIconPx);
    }

    [Test]
    [Arguments("972000123", "vessels.urn:mrn:imo:mmsi:211000009", "AIS-MOB")]
    [Arguments(null, "vessels.urn:mrn:imo:mmsi:970000456", "SART")]
    public async Task Beacon_IsTheControllersClassification_OfMmsiAndContext(string? mmsi, string context, string text)
    {
        // AisSart on the MMSI, else on the context's MMSI: the same test that
        // raises the SART alarm, whatever else the identity says.
        var identity = Identity() with { Mmsi = mmsi, DisplayName = null, SartCategory = null };
        var (_, labels) = Build(Vessel(context, identity: identity) with { Label = AisLabel.Hidden });
        var name = Of(Candidates(labels, Closed(ChartGate.All)), AisLabelKind.Name).Single();
        await Assert.That(name.Text).IsEqualTo(text);
        await Assert.That(name.Priority).IsEqualTo(LabelPriority.Distress);
        await Assert.That(name.SymbolSizePx).IsEqualTo(AisSymbols.BeaconIconPx);
    }

    [Test]
    public async Task Beacon_IsClassifiedAgainWhenItsIdentityChanges()
    {
        var v = Vessel(A, identity: Identity("Plain"));
        var (scene, labels) = Build(v);
        await Assert.That(Candidates(labels, Closed(ChartGate.All))).IsEmpty();
        scene.Apply(Delta(2, 1, [v with { Static = Identity("Plain") with { Mmsi = "974000001" } }]));
        var name = Of(Candidates(labels, Closed(ChartGate.All)), AisLabelKind.Name).Single();
        await Assert.That(name.Priority).IsEqualTo(LabelPriority.Distress);
        scene.Apply(Delta(3, 2, [v with { Static = Identity("Plain") }]));
        await Assert.That(Candidates(labels, Closed(ChartGate.All))).IsEmpty();
    }

    [Test]
    public async Task BeaconText_KeepsAnUnknownCategory()
    {
        await Assert.That(AisSymbols.BeaconText("SART-TEST")).IsEqualTo("SART-TEST");
    }

    [Test]
    [Arguments(ChartGate.Harbour)]
    [Arguments(ChartGate.LabelsOff)]
    [Arguments(ChartGate.Zoom11)]
    public async Task Name_InTheCpaAlarmBand_KeepsTheGates_WhileItsChipShows(ChartGate gate)
    {
        // With its chip on the chart an alarmed target's name keeps the
        // gates; the chip carries the alarm, and a symbol-only candidate
        // keeps every label off the marker.
        var (scene, labels) = Build(Threat(Vessel(A, identity: Identity()), AisCpaOverlay.Alarm));
        var all = Candidates(labels, Closed(gate));
        await Assert.That(Of(all, AisLabelKind.Name)).IsEmpty();
        await Assert.That(Of(all, AisLabelKind.CpaChip).Single().Priority).IsEqualTo(LabelPriority.Danger);
        var symbol = Of(all, AisLabelKind.Symbol).Single();
        await Assert.That(symbol.Anchor).IsEqualTo(scene.Positions[0]);
        await Assert.That(symbol.Text).IsEqualTo("");
        await Assert.That(symbol.SymbolSizePx).IsEqualTo(AisSymbols.PulseRingPx);
        await Assert.That(symbol.Priority).IsEqualTo(LabelPriority.Danger);
        await Assert.That((symbol.OffsetXPx, symbol.OffsetYPx, symbol.Align)).IsEqualTo((0f, 0f, LabelAlign.Center));
    }

    /// <summary>The three ways an alarm-band target has no chip.</summary>
    public static IEnumerable<Func<AisVesselPayload>> AlarmsWithoutAChip()
    {
        var v = Vessel(A, identity: Identity("Freya"));
        // A plugin alarm while the own fix is lost: no CPA point, no overlay.
        yield return () => v with { CpaThreat = "alarm", MarkerTone = AisTone.Danger, Pulse = true };
        // An overlay without the own CPA point: the target side only.
        yield return () => Threat(v, AisCpaOverlay.Alarm, ownLat: null, ownLon: null);
        // The band held by hysteresis past TCPA: not closing, so no overlay
        // and no figures.
        yield return () => v with { CpaThreat = "alarm", MarkerTone = AisTone.Danger, Pulse = true, TcpaMin = null, CpaNm = null };
    }

    [Test]
    [MethodDataSource(nameof(AlarmsWithoutAChip))]
    public async Task Name_InTheCpaAlarmBand_WithoutAChip_PassesEveryGate(AisVesselPayload alarmed)
    {
        // Its name is the only text that says which target is alarmed.
        var (_, labels) = Build(alarmed, Vessel(B, identity: Identity("Bodil")));
        var all = Candidates(labels, Closed(ChartGate.All));
        await Assert.That(Of(all, AisLabelKind.CpaChip)).IsEmpty();
        var name = Of(all, AisLabelKind.Name).Single();
        await Assert.That(name.Text).IsEqualTo("Freya");
        await Assert.That(name.Priority).IsEqualTo(LabelPriority.Danger);
        await Assert.That(Of(all, AisLabelKind.Symbol)).IsEmpty();
    }

    [Test]
    public async Task AlarmBand_WithNoShownName_OffersItsSymbol()
    {
        // The sender hides the name of a long-silent target; the alarmed
        // marker is still reserved.
        var (scene, labels) = Build(Vessel(A, identity: Identity()) with
        {
            CpaThreat = "alarm", Pulse = true, Label = AisLabel.Hidden,
        });
        var all = Candidates(labels, Open);
        var symbol = all.Single();
        await Assert.That((AisLabelKind)(symbol.Key & 3)).IsEqualTo(AisLabelKind.Symbol);
        await Assert.That(symbol.Text).IsEqualTo("");
        await Assert.That(symbol.SymbolSizePx).IsEqualTo(AisSymbols.PulseRingPx);
        await Assert.That(labels.TryResolve(symbol.Key, out int slot, out var kind)).IsTrue();
        await Assert.That((slot, kind)).IsEqualTo((0, AisLabelKind.Symbol));
        await Assert.That(symbol.Anchor).IsEqualTo(scene.Positions[0]);
    }

    [Test]
    [Arguments(12.0)]
    [Arguments(18.0)]
    [Arguments(double.MaxValue)]
    public async Task Name_ShowsFromTheMinimumZoom(double zoom)
    {
        var (_, labels) = Build(Vessel(A, identity: Identity()));
        await Assert.That(Candidates(labels, Open with { Zoom = zoom }).Length).IsEqualTo(1);
    }

    [Test]
    [Arguments("SART")]
    [Arguments("MOB")]
    [Arguments("EPIRB")]
    public async Task Name_OfADistressBeacon_IsDistress(string category)
    {
        // Distress ranks above every CPA alarm: a new MOB is placed first.
        var (_, labels) = Build(Vessel(A, identity: Identity(sart: category)));
        await Assert.That(Candidates(labels, Open)[0].Priority).IsEqualTo(LabelPriority.Distress);
    }

    [Test]
    [Arguments(AisCpaOverlay.Alarm, LabelPriority.Danger)]
    [Arguments(AisCpaOverlay.Warn, LabelPriority.Warn)]
    [Arguments(AisCpaOverlay.None, LabelPriority.NamedVessel)]
    public async Task Name_PriorityFollowsTheCpaBand(AisCpaOverlay overlay, LabelPriority expected)
    {
        var v = Vessel(A, identity: Identity());
        var (_, labels) = Build(overlay == AisCpaOverlay.None ? v : Threat(v, overlay));
        await Assert.That(Of(Candidates(labels, Open), AisLabelKind.Name)[0].Priority).IsEqualTo(expected);
    }

    [Test]
    [Arguments("alarm", LabelPriority.Danger)]
    [Arguments("warn", LabelPriority.Warn)]
    public async Task Name_PriorityFollowsTheBand_EvenWithoutAnOverlay(string band, LabelPriority expected)
    {
        // A Collision Alerts alarm while the own fix is lost: no CPA point,
        // so no overlay and no chip, and the name is the only label the
        // alarmed target has. It must not be the one the placer drops, and
        // with every gate closed only the alarm's name stays.
        var (_, labels) = Build(Vessel(A, identity: Identity()) with { CpaThreat = band });
        var all = Candidates(labels, Open);
        await Assert.That(all.Length).IsEqualTo(1);
        await Assert.That(all[0].Priority).IsEqualTo(expected);
        var closed = Candidates(labels, Closed(ChartGate.All));
        if (expected == LabelPriority.Danger) await Assert.That(closed.Single().Priority).IsEqualTo(LabelPriority.Danger);
        else await Assert.That(closed).IsEmpty();
    }

    // --- CPA chips ---------------------------------------------------------

    [Test]
    public async Task AlarmChip_IsDanger_OnTheSegmentMiddle_WithTheLeafletText()
    {
        // Own CPA point 54.02 N 11.00 E, target CPA point 54.01 N 11.01 E:
        // over 200 px apart at zoom 14, so the chip sits on the line.
        var (scene, labels) = Build(Threat(Vessel(A, identity: Identity(title: "Freya")), AisCpaOverlay.Alarm,
            cpaNm: 0.12, tcpaMin: 9));
        var chip = Of(Candidates(labels, Open), AisLabelKind.CpaChip).Single();
        var own = scene.OwnCpaPoints[0];
        var target = scene.CpaPoints[0];
        await Assert.That(chip.Text).IsEqualTo("Freya\n0.12nm  T -9′");
        await Assert.That(chip.Priority).IsEqualTo(LabelPriority.Danger);
        await Assert.That(chip.Look).IsEqualTo(LabelLook.CpaDanger);
        await Assert.That(chip.Align).IsEqualTo(LabelAlign.Center);
        await Assert.That(chip.OffsetYPx).IsEqualTo(0f);
        // The chip's anchor is the segment, not the marker: no symbol.
        await Assert.That(chip.SymbolSizePx).IsEqualTo(0f);
        await Assert.That(chip.Anchor.X).IsEqualTo((own.X + target.X) / 2);
        await Assert.That(chip.Anchor.Y).IsEqualTo((own.Y + target.Y) / 2);
    }

    [Test]
    public async Task AlarmChip_IgnoresTheNameGates()
    {
        // The Leaflet chip is a pinned tooltip, never hidden by harbour
        // mode, the labels setting or zoom.
        var (_, labels) = Build(Threat(Vessel(A, identity: Identity()), AisCpaOverlay.Alarm));
        var view = new AisLabelView(HarborMode: true, LabelsVisible: false, Zoom: 5);
        var all = Candidates(labels, view);
        await Assert.That(all.Select(c => (AisLabelKind)(c.Key & 3)))
            .IsEquivalentTo([AisLabelKind.CpaChip, AisLabelKind.Symbol], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Chip_NeedsTheOwnCpaPoint()
    {
        // Without an own fix the overlay draws the target side only: no
        // segment, no chip.
        var (_, labels) = Build(Threat(Vessel(A, identity: Identity()), AisCpaOverlay.Alarm, ownLat: null));
        await Assert.That(Of(Candidates(labels, Open), AisLabelKind.CpaChip)).IsEmpty();
    }

    [Test]
    public async Task WarnChip_ShowsOnlyWhileOpen()
    {
        var (_, labels) = Build(Threat(Vessel(A, identity: Identity()), AisCpaOverlay.Warn),
            Threat(Vessel(B, identity: Identity()), AisCpaOverlay.Warn));
        await Assert.That(Of(Candidates(labels, Open), AisLabelKind.CpaChip)).IsEmpty();
        var chips = Of(Candidates(labels, Open with { OpenWarnChip = B }), AisLabelKind.CpaChip);
        await Assert.That(chips.Length).IsEqualTo(1);
        await Assert.That(chips[0].Priority).IsEqualTo(LabelPriority.Warn);
        await Assert.That(chips[0].Look).IsEqualTo(LabelLook.CpaWarn);
        await Assert.That(labels.TryResolve(chips[0].Key, out int slot, out _)).IsTrue();
        await Assert.That(slot).IsEqualTo(1);
        await Assert.That(Of(Candidates(labels, Open with { OpenWarnChip = C }), AisLabelKind.CpaChip)).IsEmpty();
    }

    [Test]
    public async Task ChipText_IsFormattedOncePerChange()
    {
        var v = Threat(Vessel(A, identity: Identity()), AisCpaOverlay.Alarm, cpaNm: 0.25, tcpaMin: 12);
        var (scene, labels) = Build(v);
        string first = Of(Candidates(labels, Open), AisLabelKind.CpaChip)[0].Text;
        scene.Apply(Delta(2, 1, [v with { Lat = 54.001 }]));
        string moved = Of(Candidates(labels, Open), AisLabelKind.CpaChip)[0].Text;
        await Assert.That(moved).IsSameReferenceAs(first);
        scene.Apply(Delta(3, 2, [v with { TcpaMin = 11 }]));
        await Assert.That(Of(Candidates(labels, Open), AisLabelKind.CpaChip)[0].Text).IsEqualTo("Freya\n0.25nm  T -11′");
    }

    [Test]
    public async Task ChipText_WithoutFigures_IsTheTitle()
    {
        var v = Threat(Vessel(A, identity: Identity(title: "Freya")), AisCpaOverlay.Alarm) with { CpaNm = null };
        var (scene, labels) = Build(v);
        await Assert.That(Of(Candidates(labels, Open), AisLabelKind.CpaChip)[0].Text).IsEqualTo("Freya");
        scene.Apply(Delta(2, 1, [v with { CpaNm = 0.3, TcpaMin = double.PositiveInfinity }]));
        await Assert.That(Of(Candidates(labels, Open), AisLabelKind.CpaChip)[0].Text).IsEqualTo("Freya");
        scene.Apply(Delta(3, 2, [v with { CpaNm = 0.3 }]));
        await Assert.That(Of(Candidates(labels, Open), AisLabelKind.CpaChip)[0].Text).IsEqualTo("Freya\n0.30nm  T -9′");
    }

    // --- chip placement (cpaChipCompact) -----------------------------------

    [Test]
    public async Task ChipCompact_GoesCompactUnder70AndBackOver90()
    {
        await Assert.That(AisLabelCandidates.ChipCompact(69, false)).IsTrue();
        await Assert.That(AisLabelCandidates.ChipCompact(91, true)).IsFalse();
    }

    [Test]
    [Arguments(70.0)]
    [Arguments(75.0)]
    [Arguments(80.0)]
    [Arguments(85.0)]
    [Arguments(90.0)]
    public async Task ChipCompact_HoldsThePreviousPlacementInsideTheBand(double px)
    {
        // A target hovering around 80 px must not flap every push.
        await Assert.That(AisLabelCandidates.ChipCompact(px, true)).IsTrue();
        await Assert.That(AisLabelCandidates.ChipCompact(px, false)).IsFalse();
    }

    [Test]
    public async Task ChipCompact_FirstPlacementInsideTheBandSplitsAtTheMidpoint()
    {
        await Assert.That(AisLabelCandidates.ChipCompact(79, null)).IsTrue();
        await Assert.That(AisLabelCandidates.ChipCompact(81, null)).IsFalse();
    }

    [Test]
    public async Task ChipCompact_DegenerateLengths()
    {
        await Assert.That(AisLabelCandidates.ChipCompact(0, false)).IsTrue();
        await Assert.That(AisLabelCandidates.ChipCompact(1e6, true)).IsFalse();
    }

    /// <summary>A zoom at which the CPA points of <see cref="Threat"/>'s
    /// default geometry are <paramref name="px"/> apart on screen.</summary>
    private static double ZoomFor(AisScene scene, double px)
    {
        var own = scene.OwnCpaPoints[0];
        var target = scene.CpaPoints[0];
        double world = Math.Sqrt(Math.Pow(target.X - own.X, 2) + Math.Pow(target.Y - own.Y, 2));
        return Math.Log2(px / (world * MapCamera.TileSizePx));
    }

    [Test]
    public async Task Chip_MovesAboveAShortSegmentWithHysteresis()
    {
        var (scene, labels) = Build(Threat(Vessel(A, identity: Identity()), AisCpaOverlay.Alarm));
        LabelCandidate ChipAt(double px) => Of(Candidates(labels, Open with { Zoom = ZoomFor(scene, px) }), AisLabelKind.CpaChip)[0];

        var shortChip = ChipAt(60);
        await Assert.That(shortChip.Align).IsEqualTo(LabelAlign.Above);
        // Leaflet lifts a "top" tooltip by its offset (-6) plus the -6 px
        // margin-top leaflet.css gives .leaflet-tooltip-top (line 612): 12 px.
        await Assert.That(shortChip.OffsetYPx).IsEqualTo(-12f);
        await Assert.That(ChipAt(85).Align).IsEqualTo(LabelAlign.Above);
        await Assert.That(ChipAt(95).Align).IsEqualTo(LabelAlign.Center);
        await Assert.That(ChipAt(75).Align).IsEqualTo(LabelAlign.Center);
    }

    [Test]
    public async Task Chip_PlacesAfreshOnceTheSegmentWent()
    {
        var v = Threat(Vessel(A, identity: Identity()), AisCpaOverlay.Alarm);
        var (scene, labels) = Build(v);
        await Assert.That(Of(Candidates(labels, Open with { Zoom = ZoomFor(scene, 60) }), AisLabelKind.CpaChip)[0].Align)
            .IsEqualTo(LabelAlign.Above);
        double zoom85 = ZoomFor(scene, 85);
        scene.Apply(Delta(2, 1, [v with { CpaOverlay = AisCpaOverlay.None }]));
        await Assert.That(Of(Candidates(labels, Open with { Zoom = zoom85 }), AisLabelKind.CpaChip)).IsEmpty();
        scene.Apply(Delta(3, 2, [v]));
        // 85 px with no previous placement: the midpoint split says "on the line".
        await Assert.That(Of(Candidates(labels, Open with { Zoom = zoom85 }), AisLabelKind.CpaChip)[0].Align)
            .IsEqualTo(LabelAlign.Center);
    }

    [Test]
    public async Task Chip_AcrossTheAntimeridian_MeasuresTheShortWay()
    {
        // Own CPA point at 179.9995 E, target's at 179.9995 W: 0.001 deg
        // apart, not a world apart. At zoom 14 that is ~12 px: compact.
        var (scene, labels) = Build(Threat(Vessel(A, lat: 0, lon: 179.99, identity: Identity()), AisCpaOverlay.Alarm,
            cpaLat: 0, cpaLon: -179.9995, ownLat: 0, ownLon: 179.9995));
        var chip = Of(Candidates(labels, Open), AisLabelKind.CpaChip)[0];
        await Assert.That(chip.Align).IsEqualTo(LabelAlign.Above);
        await Assert.That(chip.Anchor.X).IsEqualTo(1.0).Within(1e-9);
        await Assert.That(scene.CpaPoints[0].X).IsLessThan(0.01);
    }

    // --- order ---------------------------------------------------------------

    [Test]
    public async Task Candidates_ComeMostImportantFirst_NearestFirstWithinATier()
    {
        // Beacon names, alarm chips, alarm names, alarm symbols, warning
        // chips, warning names, other names; the nearer target first.
        static AisVesselPayload At(string context, double range, AisVesselPayload v) => v with { Context = context, RangeNm = range };
        string Ctx(int i) => $"vessels.urn:mrn:imo:mmsi:{213000000 + i}";
        var plain = Vessel(A, identity: Identity("Plain"));
        var (_, labels) = Build(
            At(Ctx(0), 2.0, plain),
            At(Ctx(1), 1.0, plain with { Static = Identity("Near") }),
            At(Ctx(2), 3.0, Threat(plain with { Static = Identity("Warn") }, AisCpaOverlay.Warn)),
            At(Ctx(3), 4.0, Threat(plain with { Static = Identity("Alarm") }, AisCpaOverlay.Alarm)),
            At(Ctx(4), 5.0, Threat(plain with { Static = Identity("Hidden") }, AisCpaOverlay.Alarm) with { Label = AisLabel.Hidden }),
            At(Ctx(5), 9.0, plain with { Static = Identity("SART far", sart: "SART") }),
            At(Ctx(6), 6.0, plain with { Static = Identity("SART near", sart: "SART") }),
            At(Ctx(7), double.NaN, plain with { Static = Identity("Unknown range") }));
        var all = Candidates(labels, Open with { OpenWarnChip = Ctx(2) });
        var order = all.Select(c => (AisLabelKind)(c.Key & 3) == AisLabelKind.Symbol ? "symbol"
            : c.Text.Split('\n')[0] + ((AisLabelKind)(c.Key & 3) == AisLabelKind.CpaChip ? " chip" : "")).ToArray();
        await Assert.That(order).IsEquivalentTo(
        [
            "SART near", "SART far",
            "Alarm chip", "Hidden chip",
            "Alarm",
            "symbol",
            "Warn chip",
            "Warn",
            "Near", "Plain", "Unknown range",
        ], CollectionOrdering.Matching);
        // The Danger prefix is the first six: beacons, alarm chips, the
        // alarm name and the alarm symbol, each Distress or Danger.
        await Assert.That(labels.DangerCount).IsEqualTo(6);
        await Assert.That(all.Take(6).All(c => c.Priority.IsNeverDropped())).IsTrue();
        await Assert.That(all.Skip(6).Any(c => c.Priority.IsNeverDropped() || c.Priority.ProtectsSymbol())).IsFalse();
    }

    [Test]
    public async Task DangerCount_FollowsTheBands_AndBumpsTheVersion()
    {
        // No alarm: an empty prefix. A target entering the alarm band adds
        // its chip and name to it, and the source reports the change.
        var plain = Vessel(A, identity: Identity("Plain"));
        var (scene, labels) = Build(plain, Vessel(B, identity: Identity("Other")));
        Candidates(labels, Open);
        await Assert.That(labels.DangerCount).IsEqualTo(0);
        long version = labels.LabelVersion;

        scene.Apply(Delta(2, 1, [Threat(plain, AisCpaOverlay.Alarm)]));
        var all = Candidates(labels, Open);

        await Assert.That(labels.DangerCount).IsEqualTo(2);
        await Assert.That(all.Take(2).All(c => c.Priority == LabelPriority.Danger)).IsTrue();
        await Assert.That(labels.LabelVersion).IsGreaterThan(version);
    }

    // --- keys and versions -------------------------------------------------

    [Test]
    public async Task Keys_ResolveToTheirSlotAndKind_UntilTheVesselLeaves()
    {
        var (scene, labels) = Build(Vessel(A, identity: Identity("Alma")),
            Threat(Vessel(B, identity: Identity("Bodil")), AisCpaOverlay.Alarm));
        var all = Candidates(labels, Open);
        await Assert.That(all.Select(c => c.Key).Distinct().Count()).IsEqualTo(3);
        var resolved = all.Select(c => labels.TryResolve(c.Key, out int slot, out var kind)
            ? (c.Text, Context: scene.Context(slot), kind) : default).ToArray();
        await Assert.That(resolved).IsEquivalentTo(
        [
            ("Alma", A, AisLabelKind.Name),
            ("Bodil", B, AisLabelKind.Name),
            ("Bodil\n0.12nm  T -9′", B, AisLabelKind.CpaChip),
        ], CollectionOrdering.Any);

        long keyOfA = all.Single(c => c.Text == "Alma").Key;
        scene.Apply(Delta(2, 1, [Vessel(C, identity: Identity("Next"))], A));
        await Assert.That(scene.TryGetSlot(C, out int reused) && reused == 0).IsTrue();
        await Assert.That(labels.TryResolve(keyOfA, out _, out _)).IsFalse();
        await Assert.That(labels.TryResolve(-1, out _, out _)).IsFalse();
    }

    [Test]
    public async Task LabelVersion_MovesOnlyWhenTheCandidatesChange()
    {
        var v = Vessel(A, identity: Identity());
        var (scene, labels) = Build(v, Vessel(B, identity: Identity("Bodil")));
        labels.Rebuild(in Open);
        long v0 = labels.LabelVersion;

        labels.Rebuild(in Open);
        await Assert.That(labels.LabelVersion).IsEqualTo(v0);

        // A payload that changes nothing a label shows.
        scene.Apply(Delta(2, 1, [v with { SogKn = 7 }]));
        labels.Rebuild(in Open);
        await Assert.That(labels.LabelVersion).IsEqualTo(v0);

        scene.Apply(Delta(3, 2, [v with { Lat = 54.5 }]));
        labels.Rebuild(in Open);
        await Assert.That(labels.LabelVersion).IsEqualTo(v0 + 1);

        // Fewer candidates is a change too, and leaves no stale tail.
        labels.Rebuild(Open with { HarborMode = true });
        await Assert.That(labels.LabelVersion).IsEqualTo(v0 + 2);
        await Assert.That(labels.LabelCandidates.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Rebuild_RejectsANonFiniteZoom()
    {
        var (_, labels) = Build(Vessel(A, identity: Identity()));
        await Assert.That(() => labels.Rebuild(Open with { Zoom = double.NaN })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => labels.Rebuild(Open with { Zoom = double.PositiveInfinity })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new AisLabelCandidates(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task Rebuild_CoversEverySlot_AsTheSceneGrows()
    {
        // 40 vessels arrive after the first build: the per-slot state grows
        // with the scene.
        var (scene, labels) = Build(Vessel(A, identity: Identity()));
        labels.Rebuild(in Open);
        var more = Enumerable.Range(0, 40)
            .Select(i => Threat(Vessel($"vessels.urn:mrn:imo:mmsi:{212000000 + i}", identity: Identity($"T{i}")), AisCpaOverlay.Alarm))
            .ToArray();
        scene.Apply(Delta(2, 1, more));
        var all = Candidates(labels, Open);
        await Assert.That(Of(all, AisLabelKind.Name).Length).IsEqualTo(41);
        await Assert.That(Of(all, AisLabelKind.CpaChip).Length).IsEqualTo(40);
        await Assert.That(all.Count(c => c.Priority == LabelPriority.Danger)).IsEqualTo(80);
    }
}
