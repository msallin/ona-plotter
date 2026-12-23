using System.Diagnostics;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Services.Bench;
using static OnaPlotter.Tests.Engine.Map.LabelTestSupport;

namespace OnaPlotter.Tests.Engine.Map;

/// <summary>
/// Timings and allocations of <see cref="LabelPlacer"/>: a 500-label pass
/// within the frame budget, the Danger stage on the bench's Danger-heavy
/// scenes (<see cref="BenchLabelScenes"/>) within the bounds below, and no
/// allocation per pass or per frame once warmed up.
///
/// <para><b>The Danger stage bounds.</b> It runs, unbudgeted, in every frame
/// the camera moves, so its cost comes straight off a 16.7 ms frame. Both
/// bench scenes are far past a real harbour (400 Danger labels against a
/// handful), timed on a desktop in a Debug build, the slowest place the
/// suite runs (no JIT optimisation). 400 labels on one spot must stay under
/// 2 ms. 200 alarm targets crowded into 300 px, the worst case the caps
/// bound (<see cref="DangerLabels.MaxSearchesPerRun"/> searches through dense
/// columns), must stay inside the 4 ms frame budget the lower labels get.
/// A search that rescans the stack per move costs over 20 ms on both and
/// fails each bound at least five times over; the bench measures the
/// iPad itself.</para>
///
/// <para>Run alone: wall-clock bounds measured beside the rest of the
/// suite measure the runner's load, not the placer. A bound is on the
/// median frame of the best of several short rounds (<c>TickMs</c>), so a
/// runner loaded past its cores fails a round, not the test, while a cost
/// most frames pay still fails every round.</para>
/// </summary>
[NotInParallel]
public class LabelPlacerPerfTests
{
    private const double OneSpotBoundMs = 2.0;
    private const double CrowdBoundMs = LabelPlacer.DefaultBudgetMs;

    // The frame cost of the Danger stage (and a pass) after a change that
    // makes it run, in milliseconds: the median Tick of a round of
    // `ticks`, so a stray slow frame does not count and a cost that most
    // frames pay does; the best of `rounds` such rounds, so a round in which
    // a loaded runner took the CPU away measures the runner, not the placer
    // (as Allocations.MinOf takes the fewest bytes of several rounds). Also
    // that round's 95th percentile, for the log.
    private static (double Median, double P95) TickMs(LabelPlacer placer, Action change, int rounds = 15, int ticks = 21)
    {
        for (int warm = 0; warm < 10; warm++)
        {
            change();
            placer.Tick(0);
        }
        var times = new double[ticks];
        (double Median, double P95) best = (double.MaxValue, double.MaxValue);
        for (int round = 0; round < rounds; round++)
        {
            for (int t = 0; t < ticks; t++)
            {
                change();
                long start = Stopwatch.GetTimestamp();
                placer.Tick(0);
                times[t] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            Array.Sort(times);
            if (times[ticks / 2] < best.Median) best = (times[ticks / 2], times[(int)(ticks * 0.95)]);
        }
        return best;
    }

    // A pan that goes nowhere, a quarter pixel left and back: each frame
    // moves the camera, and every round times the same scene.
    private static Action Sway(MapCamera camera)
    {
        double dx = 0.25;
        return () => camera.PanByScreen(dx = -dx, 0);
    }

    private static double BestTickMs(LabelPlacer placer, Action change, int runs = 30)
    {
        double best = double.MaxValue;
        for (int run = 0; run < runs; run++)
        {
            change();
            long start = Stopwatch.GetTimestamp();
            placer.Tick(0);
            best = Math.Min(best, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        return best;
    }

    private static LabelPlacer DangerPlacer(MapCamera camera, LabelCandidate[] scene)
    {
        var placer = new LabelPlacer(camera, BenchLabelScenes.Metrics, budgetMs: 1e9, minPassInterval: TimeSpan.Zero);
        placer.AddSource(new FakeLabelSource(scene));
        placer.Tick(0);
        return placer;
    }

    [Test]
    [Category(TestCategories.Perf)]
    public async Task Pass_Of500Labels_FitsTheBudget()
    {
        // The helm-iPad scene the fuzz test uses, with the system clock: one
        // pass, best of several.
        var camera = Camera(bearingDeg: 12);
        var placer = Placer(camera, budgetMs: 1e9);
        placer.AddSource(new FakeLabelSource(LabelPlacerFuzzTests.RandomScene(new Random(500), camera, 500)));
        double best = BestTickMs(placer, placer.Invalidate, runs: 50);
        Console.WriteLine($"LabelPlacer: 500 labels, best pass {best * 1000:F0} us, placed {placer.Placed.Length}");
        await Assert.That(placer.IsComplete).IsTrue();
        await Assert.That(best).IsLessThan(LabelPlacer.DefaultBudgetMs).Because($"best of 50 took {best:F3} ms");
    }

    [Test]
    [Category(TestCategories.Perf)]
    public async Task DangerStage_400OnOneSpot_UnderTwoMilliseconds()
    {
        var camera = Camera();
        var placer = DangerPlacer(camera, BenchLabelScenes.OneSpot(camera));
        var (median, p95) = TickMs(placer, Sway(camera));
        Console.WriteLine($"LabelPlacer: 400 Danger labels on one spot, median frame {median * 1000:F0} us, p95 {p95 * 1000:F0} us");
        await Assert.That(placer.Placed.Length).IsEqualTo(BenchLabelScenes.OneSpotLabels);
        await Assert.That(median).IsLessThan(OneSpotBoundMs).Because($"the best round's median took {median:F3} ms");
    }

    [Test]
    [Category(TestCategories.Perf)]
    public async Task DangerStage_200AlarmTargetsCrowded_InsideTheFrameBudget()
    {
        var camera = Camera();
        var placer = DangerPlacer(camera, BenchLabelScenes.AlarmCrowd(camera));
        var (median, p95) = TickMs(placer, Sway(camera));
        Console.WriteLine($"LabelPlacer: 200 alarm targets (400 Danger labels) over 300 px, median frame {median * 1000:F0} us, p95 {p95 * 1000:F0} us");
        await Assert.That(placer.Placed.Length).IsEqualTo(2 * BenchLabelScenes.AlarmTargets);
        await Assert.That(median).IsLessThan(CrowdBoundMs).Because($"the best round's median took {median:F3} ms");
    }

    [Test]
    public async Task BenchScenes_AreDeterministic()
    {
        var camera = Camera();
        var a = BenchLabelScenes.AlarmCrowd(camera);
        var b = BenchLabelScenes.AlarmCrowd(camera);
        await Assert.That(a.SequenceEqual(b)).IsTrue();
        await Assert.That(a.Length).IsEqualTo(2 * BenchLabelScenes.AlarmTargets);
        await Assert.That(a.All(c => c.Priority == LabelPriority.Danger)).IsTrue();
        await Assert.That(BenchLabelScenes.OneSpot(camera).Select(c => c.Anchor).Distinct().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task PassAfterWarmUp_AllocatesNothing()
    {
        var camera = Camera(bearingDeg: 47);
        var source = new FakeLabelSource(LabelPlacerFuzzTests.RandomScene(new Random(3), camera, 500));
        var placer = Placer(camera, Stepping(0.5));
        placer.AddSource(source);
        RunToCompletion(placer);
        // Warm-up: the arrays grow to what these views need.
        PanAndPlace(camera, source, placer);
        camera.PanByScreen(-20, 0);

        // Each run places twenty more views; the fewest bytes of five.
        long allocated = Allocations.MinOf(() => PanAndPlace(camera, source, placer), warmUp: 10);
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task UnseenViewAfterWarmUp_AllocatesNothing()
    {
        // Warmed up on a few passes of the scene, then a view never placed
        // before: the storage already holds what any view of it needs.
        var camera = Camera(bearingDeg: 47);
        var source = new FakeLabelSource(LabelPlacerFuzzTests.RandomScene(new Random(3), camera, 500));
        var placer = Placer(camera, Stepping(0.5));
        placer.AddSource(source);
        for (int i = 0; i < 5; i++)
        {
            source.Touch();
            RunToCompletion(placer);
        }
        // Every run pans to a view the placer has not placed.
        long allocated = Allocations.MinOf(() =>
        {
            camera.PanByScreen(150, 80);
            camera.Settle();
            RunToCompletion(placer);
        }, warmUp: 10);
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task DangerStageEveryFrame_AllocatesNothing()
    {
        // A pan over the alarm crowd: the Danger stage runs every frame and
        // allocates nothing.
        var camera = Camera();
        var scene = BenchLabelScenes.AlarmCrowd(camera);
        var placer = new LabelPlacer(camera, BenchLabelScenes.Metrics, budgetMs: 1e9);
        placer.AddSource(new FakeLabelSource(scene));
        for (int i = 0; i < 20; i++)
        {
            camera.PanByScreen(i % 2 == 0 ? 3 : -3, 1);
            placer.Tick(0);
        }
        long allocated = Allocations.MinOf(() =>
        {
            for (int i = 0; i < 20; i++)
            {
                camera.PanByScreen(i % 2 == 0 ? 3 : -3, 1);
                placer.Tick(0);
            }
        });
        await Assert.That(allocated).IsEqualTo(0L);
    }

    // Twenty views a pixel apart, each placed after a data change, after a
    // move, and followed by an idle frame.
    private static void PanAndPlace(MapCamera camera, FakeLabelSource source, LabelPlacer placer)
    {
        for (int i = 0; i < 20; i++)
        {
            source.Touch();
            RunToCompletion(placer);
            camera.PanByScreen(1, 0);
            RunToCompletion(placer);
            placer.Tick(0);
        }
    }

    private static SteppingTimeProvider Stepping(double ms) => new(TimeSpan.FromMilliseconds(ms));
}
