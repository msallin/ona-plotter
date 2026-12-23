using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MapFrame"/>'s probes while an origin is offline: what makes
/// a demand (a visible tile held for the first time in the offline spell
/// that never failed) and what does not, how far apart probes are, and
/// that panning and probing offline allocate nothing.
/// </summary>
public class MapFrameProbeTests
{
    private const int Osm = 1, Seamark = 2, Extra = 3;

    private sealed class Rig
    {
        public MapCamera Cam { get; } = new(1024, 768);
        public RecordingSink Sink { get; } = new();
        public MapFrame Frame { get; }

        public Rig(double zoom = 12, string osm = "osm/{z}/{x}/{y}.png", string seamark = "seamark/{z}/{x}/{y}.png")
        {
            Cam.JumpTo(Projection.ToWorld(54.3233, 10.1394), zoom, 0);
            Frame = new MapFrame(Cam, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3), Sink, gridPhaseMs: 0);
            Frame.AddChart(Osm, new ChartTileSource("osm", 1, 18, 0), 1, osm);
            Frame.AddChart(Seamark, new ChartTileSource("seamark", 1, 18, 0), 1, seamark);
        }

        public ChartTiles Chart(int source) => Frame.Charts.Single(c => c.Source == source);

        public IEnumerable<TileKey> Visible(int source) => Chart(source).Selection.Visible.ToArray().Select(t => new TileKey(source, t.Id));
    }

    // Both charts' tiles (one origin) requested and failed with status 0
    // at 100 ms: offline, first probe at 30 s.
    private static Rig Offline(double zoom = 12)
    {
        var r = new Rig(zoom);
        r.Frame.Tick(16);
        foreach (var (id, _) in r.Sink.Requests.ToList()) r.Frame.OnTileFailed(id, 0, 100);
        r.Sink.Clear();
        return r;
    }

    // Serves the probe due at `due` and fails it with status 0 at `at`.
    private static (int Id, TileKey Key) FailProbe(Rig r, double due, double at)
    {
        r.Sink.Clear();
        r.Frame.Tick(due);
        var probe = r.Sink.Requests.Single();
        r.Frame.OnTileFailed(probe.Id, 0, at);
        r.Sink.Clear();
        return probe;
    }

    // Probes at 30, 60 and 120 s failed: the next is due at 240 s.
    private static Rig BackedOff()
    {
        var r = Offline();
        FailProbe(r, 30_000, 30_100);
        FailProbe(r, 60_000, 60_100);
        FailProbe(r, 120_000, 120_100);
        return r;
    }

    private static bool Demand(MapFrame frame) => frame.Links.HasDemand(0);

    // --- What is not a demand ------------------------------------------------

    [Test]
    public async Task FewerRings_BringNothingNew_NoDemand()
    {
        var r = BackedOff();
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(240_000.0);
        r.Chart(Osm).Rings = 0;
        r.Chart(Seamark).Rings = 0;
        r.Frame.Tick(125_000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(240_000.0);
    }

    [Test]
    public async Task AZoomWithinOneTileZoom_BringsNothingNew_NoDemand()
    {
        var r = BackedOff();
        var before = r.Visible(Osm).ToHashSet();
        r.Cam.SetZoom(12.45);
        r.Frame.Tick(125_000);
        await Assert.That(r.Visible(Osm).All(before.Contains)).IsTrue();
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(240_000.0);
    }

    [Test]
    public async Task MoreRings_RingTilesNeverMakeADemand()
    {
        // The ring grows by new tiles never requested: still no demand.
        var r = BackedOff();
        r.Chart(Seamark).Rings = 2;
        r.Frame.Tick(125_000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(240_000.0);
    }

    [Test]
    public async Task APanThatBringsOnlyTilesThatFailed_IsNoDemand()
    {
        // One tile to the side: the old ring column, all of it failed
        // with status 0 when offline began, comes into view.
        var r = BackedOff();
        var ring = r.Chart(Osm).Selection.Ring.ToArray().Select(t => new TileKey(Osm, t.Id)).ToHashSet();
        var visible = r.Visible(Osm).ToHashSet();
        r.Cam.PanByScreen(256, 0);
        r.Frame.Tick(125_000);
        var brought = r.Visible(Osm).Where(k => !visible.Contains(k)).ToArray();
        await Assert.That(brought.Length).IsGreaterThan(0);
        await Assert.That(brought.All(ring.Contains)).IsTrue();
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(240_000.0);
    }

    [Test]
    public async Task ARing404ComingIntoView_IsNoDemand()
    {
        // A ring prefetch 404'd before the link went down; a pan brings it
        // into view: it already failed, so it makes no demand.
        var r = new Rig();
        r.Frame.Tick(16);
        var visible = r.Visible(Osm).ToHashSet();
        int minX = visible.Min(k => k.Tile.X), minY = visible.Min(k => k.Tile.Y), maxY = visible.Max(k => k.Tile.Y);
        var left = new TileKey(Osm, r.Chart(Osm).Selection.Ring.ToArray().First(t => t.Id.X == minX - 1 && t.Id.Y > minY && t.Id.Y < maxY).Id);
        foreach (var (id, key) in r.Sink.Requests.ToList())
            r.Frame.OnTileFailed(id, key == left ? 404 : 0, 100);
        r.Sink.Clear();
        FailProbe(r, 30_000, 30_100);
        FailProbe(r, 60_000, 60_100);
        // The view moves one tile: the 404'd tile comes into view.
        r.Cam.PanByScreen(256, 0);
        r.Frame.Tick(70_000);
        await Assert.That(r.Chart(Osm).Selection.IsVisible(left.Tile)).IsTrue();
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(120_000.0);
    }

    [Test]
    public async Task AContextRestoreInAStillView_KeepsTheBackoff()
    {
        var r = BackedOff();
        r.Frame.Invalidate();
        r.Frame.Tick(125_000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(240_000.0);
    }

    [Test]
    public async Task AContextRestore_OfLoadedTiles_KeepsTheBackoff()
    {
        // The chart's view loaded; the link died on the rings. After a
        // context loss the loaded tiles come back pending, not brought by
        // the view: no demand.
        var r = new Rig();
        r.Frame.Tick(16);
        var visible = r.Visible(Osm).ToHashSet();
        foreach (var (id, key) in r.Sink.Requests.ToList())
        {
            if (visible.Contains(key)) r.Frame.OnTileLoaded(id, 256, 256, 100);
            else r.Frame.OnTileFailed(id, 0, 100);
        }
        r.Sink.Clear();
        FailProbe(r, 30_000, 30_100);
        FailProbe(r, 60_000, 60_100);
        FailProbe(r, 120_000, 120_100);
        r.Frame.Invalidate();
        r.Frame.Tick(125_000);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(0);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(240_000.0);
    }

    [Test]
    public async Task ALostTexture_IsNoDemand()
    {
        var r = new Rig();
        r.Frame.Tick(16);
        var visible = r.Visible(Osm).ToHashSet();
        var ids = new Dictionary<TileKey, int>();
        foreach (var (id, key) in r.Sink.Requests.ToList())
        {
            if (visible.Contains(key)) { r.Frame.OnTileLoaded(id, 256, 256, 100); ids[key] = id; }
            else r.Frame.OnTileFailed(id, 0, 100);
        }
        r.Sink.Clear();
        FailProbe(r, 30_000, 30_100);
        FailProbe(r, 60_000, 60_100);
        r.Frame.OnTileLost(ids.First().Value, 70_000);
        r.Frame.Tick(70_016);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(120_000.0);
    }

    // --- What is a demand ----------------------------------------------------

    [Test]
    public async Task ATileThatLeftTheRetainedSetAndCameBack_IsNew()
    {
        // Leaving the retained set forgets a tile everywhere, so the view
        // bringing it back is a demand (the probe at the next 30 s point).
        var r = BackedOff();
        r.Cam.PanByScreen(20_000, 0);
        r.Frame.Tick(125_000);
        r.Cam.PanByScreen(-20_000, 0);
        r.Frame.Tick(126_000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(150_000.0);
    }

    [Test]
    public async Task TheDemandProbe_IsTheNearestNewTile_AcrossTheOriginsCharts()
    {
        // A third chart on the same origin, added offline: its view is new.
        // The probe is one of its tiles, though the charts before it in
        // order have pending (old) tiles too.
        var r = Offline();
        FailProbe(r, 30_000, 30_100);
        FailProbe(r, 60_000, 60_100);
        r.Frame.AddChart(Extra, new ChartTileSource("extra", 1, 18, 0), 1, "extra/{z}/{x}/{y}.png");
        r.Frame.Tick(61_000);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(0);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(90_000.0);
        r.Frame.Tick(90_000);
        var probe = r.Sink.Requests.Single();
        await Assert.That(probe.Key.Source).IsEqualTo(Extra);
        await Assert.That(Demand(r.Frame)).IsFalse();
    }

    [Test]
    public async Task AFailedDemandProbe_StillCountsAsAFailedProbe()
    {
        // Level 3 (120 s). A pan's demand probe at 90 s fails: the level
        // goes to 4, so the still view's next probe is at 240 s.
        var r = Offline();
        FailProbe(r, 30_000, 30_100);
        FailProbe(r, 60_000, 60_100);
        r.Cam.PanByScreen(20_000, 0);
        r.Frame.Tick(70_000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(90_000.0);
        FailProbe(r, 90_000, 90_100);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(240_000.0);
    }

    [Test]
    public async Task NothingLeftToProbe_ThenAViewAgain_WakesForTheProbe()
    {
        // The map is hidden: the probe time finds nothing and the frame
        // stops waking. Shown again, its tiles are new (forgotten while
        // hidden): a demand, so a probe at the next 30 s point.
        var r = Offline();
        r.Cam.SetViewport(0, 768, 1);
        r.Frame.Tick(2000);
        r.Frame.Tick(30_000);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(0);
        await Assert.That(r.Frame.NextWakeMs).IsNull();
        r.Cam.SetViewport(1024, 768, 1);
        r.Frame.Tick(40_000);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(0);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(60_000.0);
        r.Frame.Tick(60_000);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task TheSpellEnding_ClearsTheDemand()
    {
        var r = Offline();
        r.Frame.Tick(30_000);
        var probe = r.Sink.Requests.Single();
        r.Sink.Clear();
        r.Cam.PanByScreen(3 * 256, 0);
        r.Frame.Tick(30_500);
        await Assert.That(Demand(r.Frame)).IsTrue();
        r.Frame.OnTileLoaded(probe.Id, 256, 256, 31_000);
        await Assert.That(r.Frame.IsOffline(Osm)).IsFalse();
        await Assert.That(Demand(r.Frame)).IsFalse();
    }

    [Test]
    public async Task ADemandWhoseTilesLeftTheView_DoesNotPinTheBackoff()
    {
        // A pan brings new tiles (a demand), a pan back takes them out of
        // view (they stay in the ring). The probe time finds no such tile
        // in view: the demand clears and the probes back off again.
        var r = BackedOff();
        r.Cam.PanByScreen(2 * 256, 0);
        r.Frame.Tick(125_000);
        r.Cam.PanByScreen(-256, 0);
        r.Frame.Tick(126_000);
        double due = r.Frame.NextWakeMs!.Value;
        for (int i = 0; i < 4; i++)
        {
            FailProbe(r, due, due + 100);
            due = r.Frame.NextWakeMs!.Value;
        }
        await Assert.That(Demand(r.Frame)).IsFalse();
        await Assert.That(due).IsGreaterThan(400_000.0);
    }

    [Test]
    public async Task AfterARestore_APanOntoFailedRingTiles_IsNoDemand()
    {
        // The restore forgets the failures; the offline origin still knows
        // those tiles, so a pan that brings the failed ring into view makes
        // no demand.
        var r = BackedOff();
        r.Frame.Invalidate();
        r.Frame.Tick(121_000);
        r.Cam.PanByScreen(256, 0);
        r.Frame.Tick(125_000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(240_000.0);
    }

    // --- Spacing -------------------------------------------------------------

    [Test]
    public async Task ALateProbeThatFailsAtOnce_TheNextIsAtLeast30sLater()
    {
        // The 30 s probe is served at 59.999 s and fails at once: the next
        // (60 s interval) is on its grid at least 30 s after that send.
        var r = Offline();
        r.Frame.Tick(59_999);
        var probe = r.Sink.Requests.Single();
        r.Sink.Clear();
        r.Frame.OnTileFailed(probe.Id, 0, 59_999.5);
        r.Frame.Tick(60_000);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(0);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(120_000.0);
    }

    [Test]
    public async Task ALostProbeAtABackedOffLevel_IsFollowedAtTheNext30sPoint()
    {
        // Level 4: the 30 s and 240 s grids part ways after 240 s. The probe
        // sent at 240 s is cancelled (its chart removed): the next is at
        // 270 s, not 480 s, and not at once.
        var r = BackedOff();
        r.Frame.Tick(240_000);
        var probe = r.Sink.Requests.Single();
        r.Sink.Clear();
        r.Frame.RemoveChart(probe.Key.Source);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(270_000.0);
    }

    [Test]
    public async Task ALeadingSpaceTemplate_IsItsOwnServer_NotThePages()
    {
        // JS fetches " https://weather.example/..." from weather.example:
        // its dead link must not hold the page's own charts.
        var r = new Rig(osm: "/signalk/charts/{z}/{x}/{y}.png", seamark: " https://weather.example/{z}/{x}/{y}.png");
        r.Frame.Tick(16);
        foreach (var (id, _) in r.Sink.Requests.Where(q => q.Key.Source == Seamark).ToList()) r.Frame.OnTileFailed(id, 0, 100);
        await Assert.That(r.Frame.IsOffline(Seamark)).IsTrue();
        await Assert.That(r.Frame.IsOffline(Osm)).IsFalse();
    }

    [Test]
    public async Task WorldCopies_OneProbePerTick_OnePerGridInterval()
    {
        var r = Offline(zoom: 1.4);
        var cells = new List<long>();
        double last = double.NegativeInfinity;
        for (double now = 1000; now < 400_000; now += 700)
        {
            r.Cam.PanByScreen(97, 0);
            if ((int)(now / 700) % 13 == 0) r.Cam.SetZoom(1 + now % 3);
            r.Frame.Tick(now);
            int n = r.Sink.Requests.Count;
            if (n > 1) throw new InvalidOperationException($"{n} probes at {now}");
            if (n == 1)
            {
                if (now - last < MapFrame.RetryMaxMs) throw new InvalidOperationException($"probes {now - last} ms apart at {now}");
                last = now;
                cells.Add((long)Math.Floor(now / MapFrame.RetryMaxMs));
                r.Frame.OnTileFailed(r.Sink.Requests[0].Id, 0, now + 1);
            }
            r.Sink.Clear();
        }
        await Assert.That(cells.Distinct().Count()).IsEqualTo(cells.Count);
        await Assert.That(cells.Count).IsGreaterThan(5);
    }

    // --- Allocation ----------------------------------------------------------

    [Test]
    public async Task PanningAndProbingOffline_AllocatesNothing()
    {
        // Holds, demands, probes, cancels and failures in a steady state.
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(Projection.ToWorld(54.3233, 10.1394), 12, 0);
        var sink = new CountingIds();
        var frame = new MapFrame(cam, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3), sink, gridPhaseMs: 0);
        frame.AddChart(Osm, new ChartTileSource("osm", 1, 18, 0), 1, "osm");
        frame.AddChart(Seamark, new ChartTileSource("seamark", 1, 18, 0), 1, "seamark");
        frame.Tick(16);
        for (int i = 0; i < sink.Count; i++) frame.OnTileFailed(sink.Ids[i], 0, 100);
        sink.Count = 0;
        double now = 1000;
        int pans = 0;
        // A pan back or forth over one area, a failure of whatever went
        // out, and an idle frame.
        Action step = () =>
        {
            cam.PanByScreen(pans++ % 2 == 0 ? 300 : -300, 0);
            frame.Tick(now);
            now += 1000;
            for (int k = 0; k < sink.Count; k++) frame.OnTileFailed(sink.Ids[k], 0, now);
            sink.Count = 0;
            frame.Tick(now);
            now += 9000;
        };
        await Assert.That(Allocations.MinOf(step, iterations: 60, warmUp: 120)).IsEqualTo(0L);
        await Assert.That(frame.IsOffline(Osm)).IsTrue();
    }

    private sealed class CountingIds : IMapFrameSink
    {
        public int[] Ids { get; } = new int[4096];
        public int Count { get; set; }
        public void SourceAdded(int source, string urlTemplate) { }
        public void SourceRemoved(int source) { }
        public void SourceSwapped(int old, int next) { }
        public void RequestTiles(ReadOnlySpan<int> requests)
        {
            for (int i = 0; i < requests.Length; i += TileRequest.Stride) Ids[Count++] = requests[i];
        }
        public void CancelTiles(ReadOnlySpan<int> ids) { }
        public void FreeTiles(ReadOnlySpan<int> ids) { }
        public void DrawChanged(ChartTiles chart) { }
    }
}
