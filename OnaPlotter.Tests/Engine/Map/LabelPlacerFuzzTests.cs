using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using static OnaPlotter.Tests.Engine.Map.LabelTestSupport;

namespace OnaPlotter.Tests.Engine.Map;

/// <summary>
/// Seeded property tests of <see cref="LabelPlacer"/> over 500 random
/// labels at random bearings and pixel ratios, placed across many budget
/// slices, then placed again after a pan (with the "shown first" order in
/// play). Every Danger label whose label, symbol or anchor is on screen is
/// placed wholly inside the viewport; no two placed labels overlap (they
/// keep the gap, even after the renderer rounds them to device pixels); no
/// label covers a protected symbol that is not its own (nor its own, once
/// moved), no name covers another mark's symbol, and no lower label a Danger
/// leader; every label sits where it
/// asked except a displaced Danger label; and every dropped label really
/// collided with something kept (greedy, never drops for nothing).
/// </summary>
public class LabelPlacerFuzzTests
{
    private const int Seeds = 25;
    private const int Labels = 500;
    // Float offsets carry ~1e-4 px of rounding at screen coordinates in
    // the thousands; the gap is 2 px, so this slack never hides a real
    // overlap.
    private const double Slack = 1e-3;
    private const double HalfGap = LabelPlacer.GapPx / 2;

    /// <summary>
    /// A crowded scene: AIS-sized labels, a third of them crowded into a
    /// 200 px harbour, about 5 % Danger (some on the very same spot),
    /// symbols on a quarter, a tenth of the anchors up to 300 px off screen,
    /// and anchors given in all three world copies.
    /// </summary>
    internal static LabelCandidate[] RandomScene(Random rng, MapCamera camera, int count)
    {
        var result = new LabelCandidate[count];
        double harbourX = rng.NextDouble() * (camera.ViewportWidth - 200);
        double harbourY = rng.NextDouble() * (camera.ViewportHeight - 200);
        for (int i = 0; i < count; i++)
        {
            double x, y;
            if (i % 3 == 0)
            {
                x = harbourX + rng.NextDouble() * 200;
                y = harbourY + rng.NextDouble() * 200;
            }
            else if (i % 10 == 1)
            {
                x = rng.NextDouble() * (camera.ViewportWidth + 600) - 300;
                y = rng.NextDouble() < 0.5 ? -rng.NextDouble() * 300 : camera.ViewportHeight + rng.NextDouble() * 300;
            }
            else
            {
                x = rng.NextDouble() * camera.ViewportWidth;
                y = rng.NextDouble() * camera.ViewportHeight;
            }
            double roll = rng.NextDouble();
            var priority = roll < 0.01 ? LabelPriority.Distress : roll < 0.05 ? LabelPriority.Danger : (LabelPriority)rng.Next((int)LabelPriority.Danger);
            if (priority == LabelPriority.Danger && i > 0 && rng.NextDouble() < 0.3)
            {
                // A second SART in the same spot as an earlier label.
                var other = result[rng.Next(i)].Anchor;
                var earlier = camera.WorldToScreen(other with { X = Projection.UnwrapNear(other.X, camera.Center.X) });
                (x, y) = (earlier.X, earlier.Y);
            }
            float w = 30 + (float)rng.NextDouble() * 130;
            float h = rng.NextDouble() < 0.9 ? 14 : 28;
            float symbol = rng.NextDouble() < 0.25 ? 10 + (float)rng.NextDouble() * 30 : 0;
            var anchor = camera.ScreenToWorld(new ScreenPoint(x, y));
            anchor = anchor with { X = anchor.X + rng.Next(-1, 2) };
            // Mostly names right of their symbol; some centred, some chips above.
            double alignRoll = rng.NextDouble();
            var (align, ox, oy) = alignRoll < 0.7 ? (LabelAlign.Right, symbol / 2 + 4, 0f)
                : alignRoll < 0.85 ? (LabelAlign.Center, 0f, 0f)
                : (LabelAlign.Above, 0f, -6f);
            result[i] = new LabelCandidate(i, anchor, ox, oy, align, priority, LabelLook.Name, FakeLabelMetrics.Text(i, w, h), symbol);
        }
        return result;
    }

    [Test]
    public async Task RandomScenes_HoldEveryPlacementInvariant()
    {
        for (int seed = 0; seed < Seeds; seed++)
        {
            var rng = new Random(seed);
            double dpr = new[] { 0.5, 1, 1.5, 2, 3 }[seed % 5];
            var camera = Camera(bearingDeg: rng.NextDouble() * 360, devicePixelRatio: dpr);
            var candidates = RandomScene(rng, camera, Labels);
            var source = new FakeLabelSource(candidates);
            // Small clock steps: every scene is placed across many slices.
            var placer = Placer(camera, new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.7)));
            placer.AddSource(source);
            RunToCompletion(placer);
            await CheckInvariants(camera, candidates, placer, dpr, $"seed {seed}");

            // A pan, so the labels shown first are partly different ones.
            camera.PanByScreen(rng.NextDouble() * 200 - 100, rng.NextDouble() * 200 - 100);
            camera.Settle();
            RunToCompletion(placer);
            await CheckInvariants(camera, candidates, placer, dpr, $"seed {seed} after the pan");
        }
    }

    [Test]
    public async Task RandomScenes_SamePlacementAtAnyBudget()
    {
        for (int seed = 100; seed < 100 + Seeds / 3; seed++)
        {
            var rng = new Random(seed);
            var camera = Camera(bearingDeg: rng.NextDouble() * 360);
            // One source for every placer: placements name it by reference.
            var source = new FakeLabelSource(RandomScene(rng, camera, Labels));
            PlacedLabel[]? first = null;
            foreach (double stepMs in new[] { 0.0, 0.2, 1.3, 4.1 })
            {
                var placer = Placer(camera, new SteppingTimeProvider(TimeSpan.FromMilliseconds(stepMs)));
                placer.AddSource(source);
                RunToCompletion(placer);
                var placed = placer.Placed.ToArray();
                first ??= placed;
                await Assert.That(FirstDifference(placed, first)).IsEqualTo(-1).Because($"seed {seed}, step {stepMs} ms");
            }
        }
    }

    [Test]
    public async Task ALoneLabel_IsShown_ExactlyWhenItsBoxMeetsTheView()
    {
        // Any size, alignment, offset and bearing, the anchor up to 3000 px
        // outside, the camera at the antimeridian in every other run.
        int shown = 0, hidden = 0, fromFar = 0;
        for (int seed = 0; seed < 3000; seed++)
        {
            var rng = new Random(seed);
            var camera = Camera(bearingDeg: rng.NextDouble() * 360);
            if (seed % 2 == 0) camera.JumpTo(Projection.ToWorld(50.8, seed % 4 == 0 ? 179.99 : -179.99));
            double x = rng.NextDouble() * (ViewportWidth + 6000) - 3000, y = rng.NextDouble() * (ViewportHeight + 1000) - 500;
            var anchor = camera.ScreenToWorld(new ScreenPoint(x, y));
            var candidate = new LabelCandidate(seed, anchor with { X = Projection.WrapX(anchor.X) },
                (float)rng.NextDouble() * 1000 - 500, (float)rng.NextDouble() * 200 - 100, (LabelAlign)rng.Next(3),
                (LabelPriority)rng.Next((int)LabelPriority.Danger), LabelLook.Name,
                FakeLabelMetrics.Text(seed, 10 + (float)rng.NextDouble() * 4000, 14), 0);
            var placer = Placer(camera);
            placer.AddSource(new FakeLabelSource(candidate));
            RunToCompletion(placer);

            bool expected = OnScreen(camera, PreferredBox(camera, candidate));
            if ((placer.Placed.Length, placer.OffscreenCount) != (expected ? (1, 0) : (0, 1)))
                Assert.Fail($"seed {seed}: placed {placer.Placed.Length}, off screen {placer.OffscreenCount}, but on screen is {expected}");
            if (!expected) hidden++;
            else shown++;
            if (expected && (x < -1000 || x > ViewportWidth + 1000)) fromFar++;
        }
        await Assert.That(shown).IsGreaterThan(500);
        await Assert.That(hidden).IsGreaterThan(500);
        await Assert.That(fromFar).IsGreaterThan(100);
    }

    private static async Task CheckInvariants(MapCamera camera, LabelCandidate[] candidates, LabelPlacer placer, double dpr, string where)
    {
        var placed = placer.Placed.ToArray();
        var placedKeys = placed.Select(p => p.Key).ToHashSet();
        var byKey = candidates.ToDictionary(c => c.Key);
        await Assert.That(placed.Length + placer.DroppedCount + placer.OffscreenCount + placer.UnmeasuredCount + placer.InvalidCount)
            .IsEqualTo(Labels).Because(where);

        // Every Danger label whose label, symbol or anchor is on screen is
        // placed, wholly inside the viewport.
        var dangers = candidates.Where(c => c.Priority.IsNeverDropped() && DangerOnScreen(camera, c)).Select(c => c.Key).ToArray();
        await Assert.That(dangers.Length).IsGreaterThan(10).Because(where);
        await Assert.That(dangers.All(placedKeys.Contains)).IsTrue().Because($"{where}: every Danger label is placed");

        var boxes = placed.Select(p => Box(camera, p)).ToArray();
        var leaders = new List<(long Key, double X0, double Y0, double X1, double Y1)>();
        for (int i = 0; i < placed.Length; i++)
        {
            var p = placed[i];
            var asked = PreferredBox(camera, byKey[p.Key]);
            bool sameBox = Math.Abs(boxes[i].Left - asked.Left) < Slack && Math.Abs(boxes[i].Top - asked.Top) < Slack;
            if (sameBox == p.HasLeader || (p.HasLeader && !p.Priority.IsNeverDropped()))
                Assert.Fail($"{where}: label {p.Key} is not where it asked to be (leader {p.HasLeader})");
            if (p.Priority.IsNeverDropped()
                && (boxes[i].Left < -Slack || boxes[i].Top < -Slack
                    || boxes[i].Right > camera.ViewportWidth + Slack || boxes[i].Bottom > camera.ViewportHeight + Slack))
                Assert.Fail($"{where}: Danger label {p.Key} is not wholly on screen");
            if (p.HasLeader)
            {
                var a = camera.WorldToScreen(p.Anchor);
                leaders.Add((p.Key, a.X, a.Y, a.X + p.LeaderEnd.X, a.Y + p.LeaderEnd.Y));
            }
        }

        // Pairwise: the gap, and no overlap on the device grid.
        for (int i = 0; i < boxes.Length; i++)
        {
            for (int j = i + 1; j < boxes.Length; j++)
            {
                if (Overlaps(Inflate(boxes[i], HalfGap - Slack), Inflate(boxes[j], HalfGap - Slack)))
                    Assert.Fail($"{where}: labels {placed[i].Key} ({placed[i].Priority}, leader {placed[i].HasLeader}) and {placed[j].Key} ({placed[j].Priority}, leader {placed[j].HasLeader}) are closer than the gap");
                if (Overlaps(DeviceRounded(boxes[i], dpr), DeviceRounded(boxes[j], dpr)))
                    Assert.Fail($"{where}: labels {placed[i].Key} and {placed[j].Key} overlap on the {dpr}x device grid");
            }
        }

        // Marks' symbols stay clear of the names of their rank and below.
        var marks = candidates
            .Where(c => c.Priority.KeepsSymbolFromLower() && c.SymbolSizePx > 0)
            .Select(c => (c.Key, Box: SymbolBox(camera, c)))
            .Where(s => OnScreen(camera, s.Box))
            .ToArray();
        for (int i = 0; i < placed.Length; i++)
        {
            if (placed[i].Priority > LabelPriorities.HighestKeptOffMarks) continue;
            foreach (var mark in marks)
            {
                if (mark.Key != placed[i].Key && Overlaps(Inflate(boxes[i], HalfGap - Slack), Inflate(mark.Box, HalfGap - Slack)))
                    Assert.Fail($"{where}: label {placed[i].Key} covers the mark {mark.Key}");
            }
        }

        // Protected symbols stay clear of every other label, and of a moved
        // Danger label its own too; leaders, as thin lines, stay clear of
        // every lower label (a Danger label placed before another was moved
        // may be crossed by that one's leader).
        var symbols = candidates
            .Where(c => c.Priority.ProtectsSymbol() && c.SymbolSizePx > 0)
            .Select(c => (c.Key, Box: SymbolBox(camera, c)))
            .Where(s => OnScreen(camera, s.Box))
            .ToArray();
        for (int i = 0; i < placed.Length; i++)
        {
            var label = Inflate(boxes[i], HalfGap - Slack);
            foreach (var symbol in symbols)
            {
                bool own = symbol.Key == placed[i].Key;
                if ((!own || placed[i].HasLeader) && Overlaps(label, Inflate(symbol.Box, HalfGap - Slack)))
                    Assert.Fail($"{where}: label {placed[i].Key} covers the symbol of {symbol.Key}");
            }
            if (placed[i].Priority.IsNeverDropped()) continue;
            foreach (var leader in leaders)
            {
                if (Crosses(leader, Inflate(boxes[i], HalfGap + LabelGrid.SegmentClearancePx - Slack)))
                    Assert.Fail($"{where}: label {placed[i].Key} covers the leader of {leader.Key}");
            }
        }

        // Greedy: a label on screen that was not placed collides, at its
        // preferred place, with a placed label, a symbol or a leader.
        foreach (var c in candidates)
        {
            if (placedKeys.Contains(c.Key)) continue;
            var box = PreferredBox(camera, c);
            if (!OnScreen(camera, box)) continue;
            await Assert.That(c.Priority.IsNeverDropped()).IsFalse().Because(where);
            var padded = Inflate(box, HalfGap + Slack);
            bool collides = boxes.Any(b => Overlaps(padded, Inflate(b, HalfGap)))
                || symbols.Any(s => s.Key != c.Key && Overlaps(padded, Inflate(s.Box, HalfGap)))
                || (c.Priority <= LabelPriorities.HighestKeptOffMarks
                    && marks.Any(s => s.Key != c.Key && Overlaps(padded, Inflate(s.Box, HalfGap))))
                || leaders.Any(l => Crosses(l, Inflate(padded, LabelGrid.SegmentClearancePx)));
            if (!collides) Assert.Fail($"{where}: label {c.Key} was dropped with nothing in its way");
        }
    }

    private static bool DangerOnScreen(MapCamera camera, in LabelCandidate c)
    {
        if (OnScreen(camera, PreferredBox(camera, c))) return true;
        var a = camera.WorldToScreen(c.Anchor with { X = Projection.UnwrapNear(c.Anchor.X, camera.Center.X) });
        if (a.X >= 0 && a.X <= camera.ViewportWidth && a.Y >= 0 && a.Y <= camera.ViewportHeight) return true;
        return c.SymbolSizePx > 0 && OnScreen(camera, SymbolBox(camera, c));
    }

    private static bool Crosses((long Key, double X0, double Y0, double X1, double Y1) l, (double Left, double Top, double Right, double Bottom) r) =>
        LabelGrid.SegmentCrossesRect(l.X0, l.Y0, l.X1, l.Y1, r.Left, r.Top, r.Right, r.Bottom);

    private static (double Left, double Top, double Right, double Bottom) SymbolBox(MapCamera camera, in LabelCandidate c)
    {
        var a = camera.WorldToScreen(c.Anchor with { X = Projection.UnwrapNear(c.Anchor.X, camera.Center.X) });
        double half = c.SymbolSizePx / 2.0;
        return (a.X - half, a.Y - half, a.X + half, a.Y + half);
    }

    private static bool OnScreen(MapCamera camera, (double Left, double Top, double Right, double Bottom) b) =>
        b.Right > 0 && b.Left < camera.ViewportWidth && b.Bottom > 0 && b.Top < camera.ViewportHeight;

    private static (double Left, double Top, double Right, double Bottom) Inflate((double Left, double Top, double Right, double Bottom) b, double by) =>
        (b.Left - by, b.Top - by, b.Right + by, b.Bottom + by);

    // Each label drawn with its top-left snapped to the nearest device
    // pixel, as the renderer does.
    private static (double Left, double Top, double Right, double Bottom) DeviceRounded((double Left, double Top, double Right, double Bottom) b, double dpr)
    {
        double left = Math.Round(b.Left * dpr) / dpr;
        double top = Math.Round(b.Top * dpr) / dpr;
        return (left, top, left + (b.Right - b.Left), top + (b.Bottom - b.Top));
    }

    private static bool Overlaps((double Left, double Top, double Right, double Bottom) a, (double Left, double Top, double Right, double Bottom) b) =>
        a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;
}
