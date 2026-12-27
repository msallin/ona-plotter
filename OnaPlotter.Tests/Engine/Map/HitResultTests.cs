using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;

namespace OnaPlotter.Tests.Engine.Map;

/// <summary>
/// <see cref="HitResult.Beats"/>: each step of the order on its own, and
/// that it is a strict total order, so the winner never depends on the
/// order the layers were tested in.
/// </summary>
public class HitResultTests
{
    private static readonly HitTarget Base = new(SceneSlot.Icons, 0, new BatchHandle(5), 5);
    private static readonly HitResult Hit = new(HitKind.Icon, Base, 3, -1);

    [Test]
    public async Task Miss_NeverBeats_AnyHitBeatsAMiss()
    {
        await Assert.That(HitResult.Miss.IsHit).IsFalse();
        await Assert.That(HitResult.Miss.Beats(HitResult.Miss)).IsFalse();
        await Assert.That(HitResult.Miss.Beats(Hit)).IsFalse();
        await Assert.That(Hit.Beats(HitResult.Miss)).IsTrue();
        // Even the lowest, farthest hit.
        var weak = new HitResult(HitKind.Fill, new HitTarget(SceneSlot.BaseCharts, int.MinValue, BatchHandle.None, long.MinValue), 1e9, -1);
        await Assert.That(weak.Beats(HitResult.Miss)).IsTrue();
    }

    [Test]
    public async Task EachStep_DecidesWhenTheEarlierOnesTie()
    {
        // Each pair differs in one step only; the first of the pair wins.
        var fill = Hit with { Kind = HitKind.Fill, Target = Base with { Slot = SceneSlot.Labels } };
        (HitResult Winner, HitResult Loser, string Step)[] pairs =
        [
            (Hit with { DistancePx = 30 }, fill with { DistancePx = 0 }, "an icon over a fill of a higher slot"),
            (Hit with { Kind = HitKind.Line }, fill, "a line over a fill of a higher slot"),
            (fill, fill with { Target = Base }, "between fills the higher slot"),
            (Hit with { Target = Base with { Slot = SceneSlot.Labels } }, Hit with { DistancePx = 0 }, "the higher slot, even when farther"),
            (Hit with { DistancePx = 2.999 }, Hit with { Target = Base with { Order = 9 } }, "the nearer, even when drawn under"),
            (Hit with { Target = Base with { Order = 1 } }, Hit with { Target = Base with { Batch = new BatchHandle(99) } }, "the higher batch order"),
            (Hit with { Target = Base with { Batch = new BatchHandle(6) } }, Hit with { Target = Base with { Key = 99 } }, "the later batch"),
            (Hit with { Target = Base with { Key = 6 } }, Hit with { Kind = HitKind.Icon, Segment = -5 }, "the later record"),
            (Hit, Hit with { Kind = HitKind.Line }, "the higher kind"),
            (Hit with { Segment = 0 }, Hit with { Segment = 1 }, "the lower segment"),
        ];
        foreach (var (winner, loser, step) in pairs)
        {
            await Assert.That(winner.Beats(loser)).IsTrue().Because(step);
            await Assert.That(loser.Beats(winner)).IsFalse().Because(step);
        }
    }

    [Test]
    public async Task Batches_CompareByHandle_KeysAsLongs()
    {
        // The later-made batch is drawn on top at equal order; keys are
        // longs, so a label key's generation in the high bits ranks too.
        var earlier = Hit with { Target = Base with { Batch = new BatchHandle(2) } };
        var later = Hit with { Target = Base with { Batch = new BatchHandle(int.MaxValue) } };
        await Assert.That(later.Beats(earlier)).IsTrue();
        var low = Hit with { Target = Base with { Key = 1L << 32 } };
        var high = Hit with { Target = Base with { Key = (1L << 33) | 1 } };
        await Assert.That(high.Beats(low)).IsTrue();
    }

    [Test]
    public async Task Equal_NeitherBeats()
    {
        var copy = Hit with { };
        await Assert.That(Hit.Beats(copy)).IsFalse();
        await Assert.That(copy.Beats(Hit)).IsFalse();
    }

    [Test]
    public async Task RandomResults_StrictTotalOrder()
    {
        // Few distinct values per field, so ties at every step are common.
        var rng = new Random(0x417);
        var results = Enumerable.Range(0, 300).Select(_ => new HitResult(
            (HitKind)rng.Next(1, 4),
            new HitTarget((SceneSlot)rng.Next(4, 7), rng.Next(2), new BatchHandle(rng.Next(1, 3)), rng.Next(3)),
            rng.Next(3), rng.Next(-1, 2))).ToArray();
        foreach (var a in results)
        {
            foreach (var b in results)
            {
                bool ab = a.Beats(b), ba = b.Beats(a);
                if (ab && ba) Assert.Fail($"{a} and {b} beat each other");
                if (!ab && !ba && a != b) Assert.Fail($"{a} and {b} are distinct but tie");
            }
        }
        await Assert.That(results.Length).IsEqualTo(300);
    }
}
