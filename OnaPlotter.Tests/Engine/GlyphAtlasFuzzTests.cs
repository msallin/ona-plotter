using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Tests.Engine.Map;
using static OnaPlotter.Tests.Engine.GlyphAtlasRoomRig;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// Random label sets, and random faults of the renderer, over a full
/// <see cref="GlyphAtlas"/>. <c>ONA_FUZZ_SEEDS</c> sets the number of seeds;
/// the faults run a quarter of them, as a run is long.
/// </summary>
public class GlyphAtlasFuzzTests
{
    private static readonly int? AskedSeeds =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int runs) && runs > 0 ? runs : null;

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task At_Rest_No_Label_Waits_That_A_Compaction_Would_Take_In(bool mixed)
    {
        // Labels of random widths, half of the Danger and Warn ones two-line
        // chips, come, go, change text, change priority
        // (mixed) and re-order, one or many at a time, in a 256 px atlas;
        // after every other step the engine is left to rest, every wake fired: no
        // label is then out that a repack keeping every slot held would take
        // in, whether into stale slots or the packing's waste, and no Distress
        // or Danger label that one over lower labels would. Nor does a frame
        // meanwhile leave a Distress label out that a repack would take in, or
        // a Danger one while they all fit. (Some are wider than the atlas, and
        // stay out.)
        int runs = AskedSeeds ?? 3;
        for (int seed = 1; seed <= runs; seed++) await Assert.That(ChangeLabels(seed, mixed)).IsNull();
    }

    // What went wrong, or null.
    private static string? ChangeLabels(int seed, bool mixed)
    {
        var rnd = new Random(seed);
        var rig = Make(GlyphAtlas.MinHeightPx);
        long next = 0;
        LabelPriority Priority() => !mixed ? LabelPriority.NamedVessel : rnd.Next(14) switch
        {
            0 or 1 => LabelPriority.Distress,
            2 or 3 => LabelPriority.Danger,
            4 or 5 => LabelPriority.Warn,
            6 or 7 => LabelPriority.Aton,
            8 or 9 => LabelPriority.Poi,
            _ => LabelPriority.NamedVessel,
        };
        LabelCandidate New() => Mixed(rig.Host, next, Text(next++, new string('a', rnd.Next(1, 40))), Priority());
        var names = Enumerable.Range(0, 40).Select(_ => New()).ToList();
        var source = new FakeLabelSource(names.ToArray());
        rig.Glyphs.AddSource(source);
        rig.Rest();
        for (int step = 0; step < 120; step++)
        {
            int op = rnd.Next(5);
            if (op == 0) names.Reverse();
            for (int k = rnd.Next(2) == 0 ? 1 : rnd.Next(1, 12); k > 0 && op > 0; k--)
            {
                int at = rnd.Next(names.Count);
                switch (op)
                {
                    case 1: names.Add(New()); break;
                    case 2: if (names.Count > 25) names.RemoveAt(at); break;
                    case 3: names[at] = Mixed(rig.Host, names[at].Key, Text(names[at].Key, new string('b', rnd.Next(1, 40))), names[at].Priority); break;
                    default: names[at] = names[at] with { Priority = Priority() }; break;
                }
            }
            rig.Offer(source, names.ToArray());
            for (int f = 0; f < 3 && rig.Bridge.FrameRequested; f++)
            {
                rig.Bridge.Frame(16);
                if (rig.Glyphs.UrgentLabelWaitsForNothing()) return $"seed {seed} step {step}: a frame left out an alarm that fits";
            }
            // Every other step comes in the hold of the one before.
            if (step % 2 == 0) continue;
            rig.Rest();
            if (rig.Glyphs.RepackWouldTakeMore()) return $"seed {seed} step {step}: a label waits at rest that a repack would take in";
        }
        return null;
    }

    [Test]
    public async Task Failing_Calls_Restores_And_Size_Changes_Leave_The_Atlas_As_The_Texture_Holds_It()
    {
        // Random faults between changes: calls that throw, contexts lost,
        // another largest size, themes, empty spells. After each the atlas
        // says of every label what the texture holds, no Danger label is out
        // and the engine comes to rest.
        int runs = (AskedSeeds + 3) / 4 ?? 4;
        for (int seed = 0; seed < runs; seed++) await Assert.That(FailCalls(seed)).IsNull();
    }

    // What went wrong, or null.
    private static string? FailCalls(int seed)
    {
        var rnd = new Random(seed);
        var rig = Make(512);
        var bridge = rig.Bridge;
        long next = 0;
        LabelCandidate New() => Mixed(rig.Host, next, Text(next++, new string('a', rnd.Next(1, 25))),
            rnd.Next(12) == 0 ? LabelPriority.Danger : (LabelPriority)rnd.Next(5));
        var names = Enumerable.Range(0, 120).Select(_ => New()).ToList();
        var source = new FakeLabelSource(names.ToArray());
        rig.Glyphs.AddSource(source);
        for (int step = 0; step < 100; step++)
        {
            int op = rnd.Next(13);
            for (int c = rnd.Next(4); c > 0; c--)
            {
                int i = rnd.Next(names.Count);
                names[i] = Mixed(rig.Host, names[i].Key, Text(names[i].Key, new string('c', rnd.Next(1, 25))), names[i].Priority);
            }
            if (op < 4) names.Add(New());
            else if (op < 7 && names.Count > 50) names.RemoveAt(rnd.Next(names.Count));
            else if (op == 7) rig.Glyphs.ThemeChanged();
            else if (op == 8)
            {
                bridge.MaxAtlasSizePx = rnd.Next(2) == 0 ? 512 : 1024;
                rig.Glyphs.ThemeChanged();
            }
            else if (op == 9) bridge.ThrowOnDrawLabels = true;
            else if (op == 10) bridge.ThrowOnMeasureLabels = true;
            else if (op == 12)
            {
                rig.Host.OnContextLost(bridge.Clock);
                bridge.Clock += rnd.Next(3000);
                rig.Host.OnContextRestored(bridge.Clock);
            }
            rig.Offer(source, op == 11 ? [] : names.ToArray());
            for (int f = rnd.Next(1, 4); f > 0 && bridge.FrameRequested; f--)
            {
                try
                {
                    bridge.Frame(rnd.Next(2) == 0 ? 16 : 700);
                }
                catch (InvalidOperationException) when (bridge.ThrowOnDrawLabels || bridge.ThrowOnMeasureLabels)
                {
                    // The fault asked for; the next frame starts over.
                }
            }
            bridge.ThrowOnDrawLabels = bridge.ThrowOnMeasureLabels = false;
            rig.Offer(source, names.ToArray());
            rig.Rest();

            if (rig.Glyphs.LeftOutDangerCount > 0) return $"seed {seed} step {step}: a Danger label is out";
            foreach (var n in names)
            {
                if (!rig.Glyphs.TryGetRect(n.Text, n.Look, out var rect)) continue;
                int x = (int)Math.Round(rect.U0 * rig.Glyphs.WidthPx), y = (int)Math.Round(rect.V0 * rig.Glyphs.HeightPx);
                if (!bridge.LabelSlots.Any(slot => slot.Text == n.Text && slot.X == x && slot.Y == y))
                    return $"seed {seed} step {step} op {op}: '{n.Text}' is not in the texture at {x},{y}";
            }
        }
        return rig.DueAt is null ? null : $"seed {seed}: a repack is due at rest";
    }
}
