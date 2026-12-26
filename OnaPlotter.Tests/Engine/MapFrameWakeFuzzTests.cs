using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.MapFrameFixture;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// The seeded fuzz over <see cref="MapFrame"/>: after every
/// <see cref="MapFrame.Tick"/>, <see cref="MapFrame.NextWakeMs"/> is null or
/// ahead, an offline origin probes at most once per grid interval and
/// within one longest backoff, and every run settles once the links are back.
/// Every other chart fills its holes from coarser tiles. The charts are
/// rotated, on high-density screens, across the date line and up to the edge
/// of the Mercator world. <c>ONA_FUZZ_SEEDS</c> sets the
/// number of seeds; each policy runs a quarter of them, as a run is long.
/// </summary>
public class MapFrameWakeFuzzTests
{
    private static readonly int Runs = Math.Max(20,
        (int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int runs) && runs > 0 ? runs : 200) / 4);

    [Test]
    [Arguments(SwapPolicy.Coverage)]
    [Arguments(SwapPolicy.Freshness)]
    public async Task Fuzz_AfterEveryTick_NextWakeMsIsNullOrAhead(SwapPolicy policy)
    {
        // Random pans, turns, zooms, hides, screens, adds, replaces (and re-replaces),
        // removes and cancels by any handle, context restores, and replies
        // (load / 0 / 503 / 404, some stamped in the past): after every
        // Tick(t), NextWakeMs is null or later than t. Anything else means
        // the host would wake every frame for nothing.
        int ticks = 0, offlineTicks = 0, probes = 0, waitingViews = 0;
        int rotated = 0, dateLine = 0, highLatitude = 0, dense = 0;
        for (int run = 0; run < Runs; run++)
        {
            var rng = new Random(0x5EED + run * 7919 + (int)policy);
            var cam = new MapCamera(1024, 768);
            bool turns = rng.Next(2) == 0;
            // Mid-ocean, on the date line, or at the edge of the world.
            double x = rng.Next(2) == 0 ? 0.5 + rng.NextDouble() * 0.01 : (rng.NextDouble() - 0.5) * 0.001;
            double y = rng.Next(3) switch { 0 => rng.NextDouble() * 0.001, 1 => 1 - rng.NextDouble() * 0.001, _ => 0.4 + rng.NextDouble() * 0.01 };
            cam.JumpTo(new WorldPoint(x, y), 10 + rng.Next(5), turns ? rng.Next(360) : 0);
            var sink = new RecordingSink();
            double phase = rng.NextDouble() * TileRetryPolicy.RefreshMaxMs;
            var frame = new MapFrame(cam, new TileBudget(200 * TileBudget.StandardTileBytes, 1.0, 3), sink, phase);
            // Per origin, the grid cell of its last probe in this offline
            // spell (null: online, or none yet).
            var lastProbeCell = new long?[3];
            var lastProbeAt = new double?[3];
            // Per origin while offline: the last probe, reply or cancel
            // of its requests, or the start of the spell.
            var lastActivity = new double?[3];
            // Three origins, each with spells of a dead link: nearly every
            // reply from it is a status 0.
            var linkDown = new bool[3];
            var originOf = new Dictionary<int, int>();
            string Template(int h)
            {
                originOf[h] = rng.Next(3);
                return $"https://o{originOf[h]}.example/t{h}/{{z}}/{{x}}/{{y}}.png";
            }
            bool OriginOffline(int o) => frame.Charts.Any(c => originOf[c.Source] == o && frame.IsOffline(c.Source));
            var drawn = new List<int>();
            var handles = new List<int>();
            int nextHandle = 1;
            var open = new List<(int Id, int Origin)>();
            // Not found: a ring tile among them is not asked for again.
            var notFound = new HashSet<int>();
            double now = 0;
            void Add()
            {
                int h = nextHandle++;
                var source = new ChartTileSource(1, 8 + rng.Next(8), rng.Next(3)) { Missing = h % 2 == 0 ? MissingTile.Coarser : MissingTile.Nothing };
                frame.AddChart(h, source, rng.Next(3), Template(h), policy);
                drawn.Add(h);
                handles.Add(h);
            }
            Add();
            for (int op = 0; op < 300; op++)
            {
                int seen = sink.Requests.Count;
                if (rng.Next(25) == 0) linkDown[rng.Next(3)] ^= true;
                switch (rng.Next(16))
                {
                    case 0: cam.PanByScreen(rng.Next(-600, 600), rng.Next(-400, 400)); break;
                    case 1: cam.SetZoom(8 + rng.NextDouble() * 9); break;
                    case 2: cam.SetViewport(rng.Next(4) == 0 ? 0 : 1024, 768, rng.Next(3) switch { 0 => 1, 1 => 1.5, _ => 3 }); break;
                    case 3: if (drawn.Count < 4) Add(); break;
                    case 4 or 5:
                        if (drawn.Count > 0)
                        {
                            int h = nextHandle++;
                            frame.ReplaceSource(drawn[rng.Next(drawn.Count)], h, Template(h), now - rng.Next(0, 3000));
                            handles.Add(h);
                        }
                        break;
                    case 6: if (handles.Count > 0) frame.RemoveChart(handles[rng.Next(handles.Count)]); break;
                    case 7: if (handles.Count > 0) frame.CancelReplacement(handles[rng.Next(handles.Count)]); break;
                    case 8: if (rng.Next(10) == 0) { frame.Invalidate(); open.Clear(); } break;
                    case 9: if (rng.Next(3) == 0) { frame.OnNetworkOnline(now - rng.Next(0, 3000)); Array.Clear(linkDown); } break;
                    case 10: if (turns) cam.SetBearing(cam.BearingDeg + rng.Next(-90, 90)); break;
                    default:
                        // Replies, some late-stamped, some for stale ids.
                        for (int k = 0; k < 6 && open.Count > 0; k++)
                        {
                            int i = rng.Next(open.Count);
                            var (id, origin) = open[i];
                            open.RemoveAt(i);
                            lastActivity[origin] = now;
                            double at = now - rng.Next(0, 5000);
                            switch (linkDown[origin] && rng.Next(10) != 0 ? 1 : rng.Next(4))
                            {
                                case 0: frame.OnTileLoaded(id, 256, 256, at); break;
                                case 1: frame.OnTileFailed(id, 0, at); break;
                                case 2: frame.OnTileFailed(id, 503, at); break;
                                default: notFound.Add(id); frame.OnTileFailed(id, 404, at); break;
                            }
                            // An answer ends the spell, and the failures after
                            // it in the same burst may start the next one: a
                            // new spell spaces its probes from its own first.
                            if (!OriginOffline(origin)) { lastProbeCell[origin] = null; lastProbeAt[origin] = null; }
                        }
                        break;
                }
                // The host's clock: a frame, or a sleep until NextWakeMs.
                now = rng.Next(3) == 0 && frame.NextWakeMs is { } wake ? Math.Max(now, wake) : now + 16 + rng.Next(0, 2000);
                var offlineBefore = new bool[3];
                for (int o = 0; o < 3; o++) offlineBefore[o] = OriginOffline(o);
                frame.Tick(now, cameraBusy: rng.Next(4) == 0);
                ticks++;
                if (cam.BearingDeg != 0) rotated++;
                if (cam.DevicePixelRatio > 1) dense++;
                if (Math.Abs(cam.Center.X - Math.Round(cam.Center.X)) * cam.Scale < 512) dateLine++;
                if (Math.Min(cam.Center.Y, 1 - cam.Center.Y) * cam.Scale < 640) highLatitude++;
                foreach (var (_, key) in sink.Requests.Skip(seen))
                    if (key.Tile.X < 0 || key.Tile.X >= 1 << key.Tile.Z || key.Tile.Y < 0 || key.Tile.Y >= 1 << key.Tile.Z)
                        throw new InvalidOperationException($"run {run} op {op}: tile {key} is off the world ({policy})");
                // An offline origin sends only probes, at most one per 30 s
                // grid interval (whatever the panning, cancelling, failing).
                for (int o = 0; o < 3; o++)
                {
                    if (!OriginOffline(o))
                    {
                        lastProbeCell[o] = null;
                        lastProbeAt[o] = null;
                        lastActivity[o] = null;
                        continue;
                    }
                    if (!offlineBefore[o])
                    {
                        lastProbeCell[o] = null;
                        lastProbeAt[o] = null;
                        lastActivity[o] = now;
                        continue;
                    }
                    int sent = sink.Requests.Skip(seen).Count(q => originOf[q.Key.Source] == o);
                    if (sent == 0) continue;
                    // A probe sent at its grid point may round just below
                    // it: the tolerance keeps it in its own interval.
                    long cell = (long)Math.Floor((now - phase) / TileRetryPolicy.RetryMaxMs + 1e-9);
                    if (sent > 1 || cell <= lastProbeCell[o])
                        throw new InvalidOperationException($"run {run} op {op}: origin {o} offline sent {sent} at {now}, cell {cell} after {lastProbeCell[o]} ({policy})");
                    // And at least 30 s after the previous probe was sent
                    // (grid points differ by rounding only).
                    if (now - lastProbeAt[o] < TileRetryPolicy.RetryMaxMs - 1e-6)
                        throw new InvalidOperationException($"run {run} op {op}: origin {o} probes {now - lastProbeAt[o]} ms apart ({policy})");
                    lastProbeCell[o] = cell;
                    lastProbeAt[o] = now;
                    lastActivity[o] = now;
                    probes++;
                }
                foreach (var cancelled in sink.Cancelled)
                    foreach (var (id, origin) in open)
                        if (id == cancelled) lastActivity[origin] = now;
                // Lower bound: an offline origin with a visible tile pending
                // and nothing of it in flight probes within one longest
                // backoff (and the 30 s spacing) of its last activity.
                for (int o = 0; o < 3; o++)
                {
                    if (lastActivity[o] is not { } since) continue;
                    if (open.Any(q => q.Origin == o) || sink.Requests.Skip(seen).Any(q => originOf[q.Key.Source] == o)) continue;
                    bool pending = frame.Charts.Any(c => originOf[c.Source] == o
                        && c.Selection.Visible.ToArray().Any(t => frame.StateOf(new TileKey(c.Source, t.Id)) == TileState.Pending));
                    if (!pending)
                    {
                        // Nothing to ask for: the wait starts with the next
                        // view that lacks a tile.
                        lastActivity[o] = now;
                        continue;
                    }
                    waitingViews++;
                    // The wake itself: a held view always has one, within a
                    // longest backoff on the grid and the spacing.
                    if (frame.NextWakeMs is not { } probeWake || probeWake > now + OriginLinks.OfflineProbeMaxMs + TileRetryPolicy.RetryMaxMs)
                        throw new InvalidOperationException($"run {run} op {op}: origin {o} offline with a pending view, wake {frame.NextWakeMs} (now {now}, {policy})");
                    if (now - since > OriginLinks.OfflineProbeMaxMs + TileRetryPolicy.RetryMaxMs)
                        throw new InvalidOperationException($"run {run} op {op}: origin {o} offline with a pending view, no probe since {since} (now {now}, {policy})");
                }
                if (frame.NextWakeMs is { } next && next <= now)
                    throw new InvalidOperationException($"run {run} op {op}: NextWakeMs {next} <= tick {now} ({policy})");
                // Liveness: a wait with nothing in flight has a wake.
                if (frame.WaitingTiles > 0 && frame.InFlightTiles == 0 && frame.NextWakeMs is null)
                    throw new InvalidOperationException($"run {run} op {op}: {frame.WaitingTiles} waits and no wake ({policy})");
                offlineTicks += handles.Any(frame.IsOffline) ? 1 : 0;
                foreach (var (id, key) in sink.Requests.Skip(seen)) open.Add((id, originOf[key.Source]));
                foreach (var (old, nxt) in sink.Swaps) { drawn.Remove(old); if (!drawn.Contains(nxt)) drawn.Add(nxt); }
                sink.Swaps.Clear();
                foreach (var removed in sink.SourcesRemoved) drawn.Remove(removed);
                sink.SourcesRemoved.Clear();
                foreach (var cancelled in sink.Cancelled) open.RemoveAll(o => o.Id == cancelled);
                sink.Cancelled.Clear();
            }
            // Liveness end to end: with every link up and every request
            // answered with a load, the frame settles with nothing of the
            // view or its rings left pending (held tiles of an origin that came back
            // included).
            frame.OnNetworkOnline(now);
            for (int guard = 0; ; guard++)
            {
                if (guard == 500) throw new InvalidOperationException($"run {run}: the frame never settled ({policy})");
                foreach (var (id, _) in open) frame.OnTileLoaded(id, 256, 256, now);
                open.Clear();
                now = frame.NextWakeMs is { } wake ? Math.Max(now + 16, wake) : now + 16;
                int seen = sink.Requests.Count;
                frame.Tick(now);
                foreach (var (id, key) in sink.Requests.Skip(seen)) open.Add((id, originOf[key.Source]));
                if (open.Count == 0 && frame.NextWakeMs is null) break;
            }
            var missing = sink.Requests.Where(q => notFound.Contains(q.Id)).Select(q => q.Key).ToHashSet();
            if (!frame.IsOverBudget)
                foreach (var chart in frame.Charts)
                    foreach (var t in (PlacedTile[])[.. chart.Selection.Visible, .. chart.Selection.Coarser, .. chart.Selection.Ring])
                        if (frame.StateOf(new TileKey(chart.Source, t.Id)) == TileState.Pending
                            && (chart.Selection.IsWanted(t.Id) || !missing.Contains(new TileKey(chart.Source, t.Id))))
                            throw new InvalidOperationException($"run {run}: tile {t.Id} of {chart.Source} left pending ({policy})");
        }
        await Assert.That(ticks).IsEqualTo(Runs * 300);
        // The link-down path is exercised, not just reachable.
        await Assert.That(offlineTicks).IsGreaterThan(ticks / 20);
        await Assert.That(probes).IsGreaterThan(Runs);
        // The lower bound was in play, not vacuous.
        await Assert.That(waitingViews).IsGreaterThan(5 * Runs);
        // And so were the views that are easy to get wrong.
        int tenth = ticks / 10;
        await Assert.That((rotated > tenth, dense > tenth, dateLine > tenth, highLatitude > tenth)).IsEqualTo((true, true, true, true));
    }
}
