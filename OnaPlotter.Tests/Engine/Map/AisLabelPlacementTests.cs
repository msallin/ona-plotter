using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Ais;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Services.Bench;
using OnaPlotter.Tests.Engine.Map.Ais;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.Map.Ais.AisPayloads;

namespace OnaPlotter.Tests.Engine.Map;

/// <summary>
/// The AIS layer's real label source (<see cref="AisLabelCandidates"/>) through
/// <see cref="LabelPlacer"/>: a SART and a target in CPA alarm get their
/// names and the alarm chip, both markers are kept clear of a lower label
/// laid across them, and with names hidden the markers are still reserved
/// through the source's symbol-only candidates.
/// </summary>
public class AisLabelPlacementTests
{
    private const double Lat = 54.0, Lon = 11.0;

    private static (MapCamera Camera, AisScene Scene, AisLabelCandidates Labels) Harbour()
    {
        var camera = new MapCamera(1366, 1024, 2);
        camera.JumpTo(Projection.ToWorld(Lat, Lon), 15);
        var scene = NewScene();
        scene.Apply(Full(1,
            Vessel(A, Lat, Lon, Identity("SART ACTIVE", sart: "SART")),
            Threat(Vessel(B, Lat + 0.002, Lon + 0.003, Identity("Freya")), AisCpaOverlay.Alarm,
                cpaLat: Lat + 0.001, cpaLon: Lon + 0.004, ownLat: Lat - 0.001, ownLon: Lon + 0.004),
            Vessel(C, Lat - 0.002, Lon - 0.003, Identity("Hilde"))));
        return (camera, scene, new AisLabelCandidates(scene));
    }

    // A lower label centred on a marker, so it lies across it.
    private static LabelCandidate Across(long key, double lat, double lon) =>
        new(key, Projection.ToWorld(lat, lon), 0, 0, LabelAlign.Center, LabelPriority.Poi, LabelLook.Name, "MARINA", 0);

    private static LabelPlacer Placer(MapCamera camera, params ILabelSource[] sources)
    {
        var placer = new LabelPlacer(camera, BenchLabelScenes.Metrics, budgetMs: 1e9, minPassInterval: TimeSpan.Zero);
        foreach (var source in sources) placer.AddSource(source);
        return placer;
    }

    [Test]
    public async Task NamesShown_BeaconAndAlarmLabelsPlaced_MarkersKeptClear()
    {
        var (camera, scene, labels) = Harbour();
        labels.Rebuild(new AisLabelView(HarborMode: false, LabelsVisible: true, Zoom: camera.Zoom));
        var lower = new FakeLabelSource(Across(1, Lat, Lon), Across(2, Lat + 0.002, Lon + 0.003));
        var placer = Placer(camera, labels, lower);
        placer.Tick(0);

        var ais = placer.Placed.ToArray().Where(p => p.Source == labels).ToArray();
        var kinds = ais.Select(p => labels.TryResolve(p.Key, out int slot, out var kind) ? (slot, kind) : (-1, kind)).ToArray();
        int sart = SlotOf(scene, A), alarm = SlotOf(scene, B);
        await Assert.That(kinds).Contains((sart, AisLabelKind.Name));
        await Assert.That(kinds).Contains((alarm, AisLabelKind.Name));
        await Assert.That(kinds).Contains((alarm, AisLabelKind.CpaChip));
        await Assert.That(ais.Single(p => p.Key == ais.First(q => labels.TryResolve(q.Key, out int s, out _) && s == sart).Key).Priority)
            .IsEqualTo(LabelPriority.Distress);
        await Assert.That(ais.Count(p => p.Priority.IsNeverDropped())).IsGreaterThanOrEqualTo(3);
        // Neither lower label is placed: each lies across a Danger marker.
        await Assert.That(placer.Placed.ToArray().Any(p => p.Source == lower)).IsFalse();
        await Assert.That(placer.UnmeasuredCount).IsEqualTo(0);
        await Assert.That(placer.InvalidCount).IsEqualTo(0);
    }

    [Test]
    public async Task NamesHidden_DangerMarkersStillReserved_NotUnmeasured()
    {
        // The labels toggle off: the source offers symbol-only candidates
        // for its Danger markers, which place nothing and keep the lower
        // labels off them. A label on the plain vessel's marker is kept.
        var (camera, _, labels) = Harbour();
        labels.Rebuild(new AisLabelView(HarborMode: false, LabelsVisible: false, Zoom: camera.Zoom));
        var lower = new FakeLabelSource(Across(1, Lat, Lon), Across(2, Lat + 0.002, Lon + 0.003), Across(3, Lat - 0.002, Lon - 0.003));
        var placer = Placer(camera, labels, lower);
        placer.Tick(0);

        var placed = placer.Placed.ToArray();
        // A beacon's name passes every gate (it is Distress); nothing else
        // of the AIS layer is placed.
        await Assert.That(placed.Where(p => p.Source == labels && !p.Priority.IsNeverDropped())).IsEmpty();
        await Assert.That(placed.Where(p => p.Source == lower).Select(p => p.Key)).Contains(3L);
        await Assert.That(placed.Where(p => p.Source == lower).Select(p => p.Key)).DoesNotContain(1L);
        await Assert.That(placed.Where(p => p.Source == lower).Select(p => p.Key)).DoesNotContain(2L);
        await Assert.That(placer.UnmeasuredCount).IsEqualTo(0);
        await Assert.That(placer.UnmeasuredDanger).IsEqualTo(0);
    }
}
