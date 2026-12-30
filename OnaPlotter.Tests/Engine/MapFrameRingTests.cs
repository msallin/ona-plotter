using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;
using static OnaPlotter.Tests.Engine.MapFrameFixture;

namespace OnaPlotter.Tests.Engine;

/// <summary>When <see cref="MapFrame"/> sends ring tiles: what holds them,
/// what does not, and that they go out without further input.</summary>
public class MapFrameRingTests
{
    private static List<TileKey> Rings(RecordingSink sink, MapFrame frame) =>
        [.. sink.Requests.Select(q => q.Key).Where(k => !frame.Charts.Single(c => c.Source == k.Source).Selection.IsVisible(k.Tile))];

    [Test]
    [Arguments(0)]
    [Arguments(404)]
    [Arguments(503)]
    public async Task AVisibleTileThatFailed_HoldsNoRings_NorDoesItsRetryInFlight(int status)
    {
        var r = new FrameRig();
        r.Tick();
        var bad = r.Visible(Osm);
        r.Frame.OnTileFailed(r.Sink.IdOf(bad), status, r.Now);
        // Loads the others, then the rings.
        foreach (var (id, key) in r.Sink.Requests.ToList())
            if (key != bad) r.Frame.OnTileLoaded(id, 256, 256, r.Now);
        r.Sink.Clear();
        r.Tick();
        Drain(r.Sink, r.Frame, r.Now);
        await Assert.That(Rings(r.Sink, r.Frame).Count).IsEqualTo(r.Frame.Charts.Sum(c => c.Selection.Ring.Length));
        if (status == 404) return; // no retry
        r.Sink.Clear();
        double due = r.Frame.NextWakeMs!.Value;
        r.Frame.Tick(due);
        await Assert.That(r.Sink.Requests.Select(q => q.Key)).IsEquivalentTo([bad]);
        // More to prefetch while the retry is under way.
        r.Sink.Clear();
        r.Chart(Seamark).Rings = 2;
        r.Frame.Tick(due + 16);
        await Assert.That(Rings(r.Sink, r.Frame).Count).IsGreaterThan(0);
    }

    [Test]
    public async Task AnOfflineOrigin_HoldsNoRingsOfAnother_NotEvenWithItsProbeInFlight()
    {
        var (cam, sink, frame) = TwoOrigins();
        Answer(sink, frame, 100);
        await Assert.That(frame.IsOffline(Seamark)).IsTrue();
        // A new area: its rain radar tiles never failed, and the probe is one.
        cam.PanByScreen(20_000, 0);
        frame.Tick(1000);
        frame.Tick(30_000);
        await Assert.That(sink.Requests.Count(q => q.Key.Source == Seamark)).IsEqualTo(1);
        foreach (var (id, key) in sink.Requests.ToList())
            if (key.Source == Osm) frame.OnTileLoaded(id, 256, 256, 30_010);
        sink.Clear();
        frame.Tick(30_016);
        Drain(sink, frame, 30_016);
        await Assert.That(sink.Requests.All(q => q.Key.Source == Osm)).IsTrue();
        await Assert.That(sink.Requests.Count).IsEqualTo(frame.Charts.Single(c => c.Source == Osm).Selection.Ring.Length);
    }

    [Test]
    public async Task AStagedSourcesVisibleTiles_HoldTheRings()
    {
        var r = new FrameRig();
        r.Tick();
        r.LoadAll();
        r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Chart(Seamark).Rings = 2;
        r.Sink.Clear();
        r.Tick();
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(r.Chart(OsmV2).Selection.Visible.Length);
        await Assert.That(r.Sink.Requests.All(q => q.Key.Source == OsmV2)).IsTrue();
        r.LoadVisible(OsmV2);
        r.Sink.Clear();
        r.Tick();
        await Assert.That(Rings(r.Sink, r.Frame).Select(k => k.Source).Distinct()).Contains(Seamark);
    }

    [Test]
    public async Task RingsGoOutInPortions_SoAPanWaitsBehindOneAtMost_AndAllComeInByThemselves()
    {
        var (cam, sink, frame, chart) = Layer(SwapPolicy.Coverage);
        chart.Rings = 2;
        frame.Tick(0);
        foreach (var (id, _) in sink.Requests) frame.OnTileLoaded(id, 256, 256, 10);
        sink.Clear();
        frame.Tick(16);
        var open = sink.Requests.ToList();
        await Assert.That(open.Count).IsEqualTo(MapFrame.RingPortion);
        // Full: no more, however many frames run.
        sink.Clear();
        frame.Tick(32);
        await Assert.That(sink.Requests.Count).IsEqualTo(0);

        cam.PanByScreen(300, 0);
        frame.Tick(48);
        await Assert.That(sink.Requests.Count).IsGreaterThan(0);
        await Assert.That(Rings(sink, frame).Count).IsEqualTo(0);
        // Some of the portion came into view: until they are in, the rings
        // wait, though everything the pan asked for is in.
        var cameIntoView = open.Where(o => chart.Selection.IsVisible(o.Key.Tile)).ToList();
        await Assert.That(cameIntoView.Count).IsGreaterThan(0);
        foreach (var (id, _) in sink.Requests) frame.OnTileLoaded(id, 256, 256, 60);
        sink.Clear();
        frame.Tick(64);
        await Assert.That(sink.Requests.Count).IsEqualTo(0);
        foreach (var (id, _) in cameIntoView) frame.OnTileLoaded(id, 256, 256, 70);
        frame.Tick(80);
        await Assert.That(sink.Requests.Count).IsEqualTo(cameIntoView.Count);

        // A reply asks for a frame; nothing else runs from here.
        var waiting = new Queue<int>(open.Except(cameIntoView).Concat(sink.Requests).Select(q => q.Id));
        for (double now = 96; waiting.TryDequeue(out int id); now += 16)
        {
            // Retained tiles behind the pan stay in flight, others were cancelled.
            if (sink.Cancelled.Contains(id)) continue;
            frame.OnTileLoaded(id, 256, 256, now);
            sink.Clear();
            frame.Tick(now);
            foreach (var (next, _) in sink.Requests) waiting.Enqueue(next);
        }
        await Assert.That(chart.Selection.Ring.ToArray().All(t => frame.StateOf(new TileKey(Osm, t.Id)) == TileState.Loaded)).IsTrue();
        await Assert.That(frame.NextWakeMs).IsNull();
    }

    [Test]
    public async Task AnOriginWhoseRingTilesHang_DoesNotHoldUpTheRingsOfAnother()
    {
        var (_, sink, frame) = TwoOrigins();
        // Weather answers for what is in view, then no more.
        foreach (var (id, _) in sink.Requests) frame.OnTileLoaded(id, 256, 256, 20);
        int hanging = 0;
        for (int done = sink.Requests.Count, i = 0; i < 200; i++)
        {
            frame.Tick(32 + 16 * i);
            for (; done < sink.Requests.Count; done++)
            {
                if (sink.Requests[done].Key.Source == Osm) frame.OnTileLoaded(sink.Requests[done].Id, 256, 256, 32 + 16 * i);
                else hanging++;
            }
        }
        await Assert.That(hanging).IsEqualTo(MapFrame.RingPortion);
        var chart = frame.Charts.Single(c => c.Source == Osm);
        await Assert.That(chart.Selection.Ring.ToArray().All(t => frame.StateOf(new TileKey(Osm, t.Id)) == TileState.Loaded)).IsTrue();
    }

    [Test]
    public async Task AZoom_AsksForVisibleTilesOnly_ThenForTheRingsOfTheLevelItEndsOn_ByItself()
    {
        var (cam, sink, frame, chart) = Layer(SwapPolicy.Coverage);
        double now = 1000;
        for (double zoom = 12; zoom <= 16; zoom += 0.25, now += 50)
        {
            cam.SetZoom(zoom);
            frame.Tick(now, cameraBusy: true);
            // Every tile comes in at once: only the zoom holds the rings.
            foreach (var (id, key) in sink.Requests.ToList())
            {
                if (!chart.Selection.IsVisible(key.Tile)) throw new InvalidOperationException($"zoom {zoom}: ring tile {key} requested");
                frame.OnTileLoaded(id, 256, 256, now);
            }
            sink.Clear();
        }
        double still = now - 50 + MapFrame.RingSettleMs;
        await Assert.That(frame.NextWakeMs).IsEqualTo(still);
        // Some of that level's ring was in view, and loaded, earlier in the zoom.
        var missing = chart.Selection.Ring.ToArray().Select(t => t.Id).Where(t => frame.StateOf(new TileKey(Osm, t)) == TileState.Pending).ToList();
        await Assert.That(missing.Count).IsGreaterThan(0);
        frame.Tick(still - 1);
        await Assert.That(sink.Requests.Count).IsEqualTo(0);
        frame.Tick(still);
        Drain(sink, frame, still);
        await Assert.That(sink.Requests.Select(q => q.Key.Tile)).IsEquivalentTo(missing);
        // Nothing left to wake for.
        await Assert.That(frame.NextWakeMs).IsNull();
    }

    [Test]
    public async Task FollowingTheBoat_KeepsPrefetching_SoEveryTileIsAskedForBeforeItIsInView()
    {
        // The camera moves in every frame, never still for the settle time.
        var (cam, sink, frame, chart) = Layer(SwapPolicy.Coverage);
        int asked = 0;
        for (int i = 0; i < 400; i++)
        {
            frame.Tick(16 * i);
            foreach (var (id, key) in sink.Requests.ToList())
            {
                if (i > 0 && chart.Selection.IsVisible(key.Tile)) throw new InvalidOperationException($"frame {i}: {key} came into view unasked");
                frame.OnTileLoaded(id, 256, 256, 16 * i);
                asked++;
            }
            sink.Clear();
            cam.PanByScreen(3, 0);
        }
        await Assert.That(asked).IsGreaterThan(chart.Selection.Visible.Length + chart.Selection.Ring.Length);
    }
}
