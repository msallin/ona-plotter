using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Seeded interleaving fuzz of <see cref="ChartLayerController"/>: chip
/// taps, Layers ticks and unticks, chart-list changes with descriptor
/// revisions (and a server chart claiming a built-in id), JS calls and
/// settings writes that answer late, JS calls that are refused, and the
/// clock moving under the retry waits, all overlapping. A model of the
/// helm tracks the choices; at quiescence the controller must agree with
/// it. Seeded: a failure reproduces by its seed.
/// </summary>
[TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
public class ChartLayerControllerFuzzTests
{
    /// <summary>200 seeds by default (about a second); CI runs 600 through
    /// <c>ONA_FUZZ_SEEDS</c>. The default range must keep runs that catch
    /// an order slot saved but never pushed: slow-storage seeds where it
    /// lands after its layer's add answered (0x0C4A_0055, 0x0C4A_0077), and
    /// first-run seeds where seeding draws inside its batch and saves the
    /// slots after (0x0C4A_003F, 0x0C4A_0042; see <see cref="RunAsync"/>).
    /// No seed is pinned for two threads running the controller at once
    /// (seen at CI's 0x0C4A_0210, 206176784): that depends on thread
    /// timing, not on the seed, and the class runs on
    /// <see cref="SingleThreadedExecutor"/>, which
    /// <c>ChartLayerControllerTests.Callers_Waiting_On_The_Same_Loop_Resume_One_At_A_Time</c>
    /// checks.</summary>
    private static readonly int Runs =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int runs) && runs > 0 ? runs : 200;
    private const int StepsPerRun = 80;

    private static readonly string[] ServerIds = ["sk-a", "sk-b", "sk-c", "sk-d"];
    private static readonly string[] AllIds =
        [BuiltInCharts.OsmIdentifier, BuiltInCharts.OpenSeaMapIdentifier, .. ServerIds];

    /// <summary>Answers the test holds back until it releases them,
    /// shared by JS and storage so their order interleaves.</summary>
    private sealed class Latency(Random rng)
    {
        public readonly List<TaskCompletionSource> Held = [];
        public double HoldRate { get; set; } = 0.35;
        /// <summary>Storage answers late more often on some seeds, so a
        /// write can still be out when the JS answers that follow it land.</summary>
        public double StorageHoldRate { get; set; } = 0.35;

        public Task Answer() => Answer(HoldRate);

        public static void Check() => SingleThreadedExecutor.RequireOneThread();

        public Task AnswerStorage() => Answer(StorageHoldRate);

        private Task Answer(double rate)
        {
            if (rng.NextDouble() >= rate) return Task.CompletedTask;
            var held = new TaskCompletionSource();
            Held.Add(held);
            return held.Task;
        }

        public void ReleaseOne(int index)
        {
            var held = Held[index];
            Held.RemoveAt(index);
            held.SetResult();
        }
    }

    /// <summary>JS as the controller sees it: a layer per id, added or
    /// removed when called (as Leaflet does), its answer immediate or held,
    /// or refused before any effect. Records the order of adds and order
    /// pushes so the test can check the stack ends in the saved order.</summary>
    private sealed class ModelJs(Random rng, Latency latency) : IMapOverlaysJs
    {
        public readonly Dictionary<string, string> Layers = new(StringComparer.Ordinal);
        public double FailRate { get; set; } = 0.2;
        public int LastAddSeq { get; private set; }
        public int LastPushSeq { get; private set; }
        public string[] LastPush { get; private set; } = [];
        private int _seq;

        private Task Answer(Action effect, string what)
        {
            Latency.Check();
            if (rng.NextDouble() < FailRate)
                return Task.FromException(new Microsoft.JSInterop.JSException($"{what} refused"));
            effect();
            return latency.Answer();
        }

        public Task AddChartLayerAsync(string id, string tileUrl, int minZoom, int maxZoom, double opacity,
            double[]? bounds, int upscaleLevels, string attribution, bool overlay) =>
            Answer(() => { Layers.TryAdd(id, tileUrl); LastAddSeq = ++_seq; }, "add");

        public Task RemoveChartLayerAsync(string id) => Answer(() => Layers.Remove(id), "remove");

        /// <summary>True from a refused order push until one is taken: the
        /// stack may lag the saved order meanwhile.</summary>
        public bool PushRefused { get; private set; }

        public Task SetChartLayerOrderAsync(string[] orderedIds)
        {
            Latency.Check();
            if (rng.NextDouble() < FailRate)
            {
                PushRefused = true;
                return Task.FromException(new Microsoft.JSInterop.JSException("order refused"));
            }
            PushRefused = false;
            LastPush = orderedIds;
            LastPushSeq = ++_seq;
            return Task.CompletedTask;
        }

        public Task SetWeatherOverlayAsync(string tileUrl, double opacity) => Task.CompletedTask;
        public Task SetWeatherOverlayOpacityAsync(double opacity) => Task.CompletedTask;
        public Task ClearWeatherOverlayAsync() => Task.CompletedTask;
        public Task SetColoredTrackAsync(TrackPolylineRun[] runs) => Task.CompletedTask;
        public Task SetServerTrackAsync(double[][] coords, bool clipToBounds) => Task.CompletedTask;
        public Task SetServerTrackClipToBoundsAsync(bool enabled) => Task.CompletedTask;
        public Task ClearServerTrackAsync() => Task.CompletedTask;
        public Task SetChartFilterAsync(string cssFilter) => Task.CompletedTask;
    }

    /// <summary>Settings that take a value at once (as AppSettingsService
    /// does) and let storage answer late.</summary>
    private sealed class SavedCharts(IEnumerable<string> enabled, IEnumerable<string> quickBar, Latency latency) : IChartSettings
    {
        private HashSet<string> _enabled = new(enabled, StringComparer.Ordinal);
        private HashSet<string> _quickBar = new(quickBar, StringComparer.Ordinal);
        private List<string> _order = [];

        public bool ChartsSeeded { get; set; } = true;
        public IReadOnlySet<string> EnabledChartIds => _enabled;
        public IReadOnlySet<string> EnabledRouteIds => new HashSet<string>();
        public IReadOnlySet<string> QuickBarChartIds => _quickBar;
        public IReadOnlyList<string> ChartOrder { get { Latency.Check(); return _order; } }
        public Task MarkChartsSeededAsync() { ChartsSeeded = true; return latency.AnswerStorage(); }
        public Task SetEnabledChartsAsync(IEnumerable<string> ids) { Latency.Check(); _enabled = new(ids, StringComparer.Ordinal); return latency.AnswerStorage(); }
        public Task SetEnabledRoutesAsync(IEnumerable<string> ids) => Task.CompletedTask;
        public Task SetQuickBarChartsAsync(IEnumerable<string> ids) { Latency.Check(); _quickBar = new(ids, StringComparer.Ordinal); return latency.AnswerStorage(); }
        public Task SetChartOrderAsync(IEnumerable<string> ids) { Latency.Check(); _order = ids.ToList(); return latency.AnswerStorage(); }
    }

    /// <summary>The name a chart shows (and toasts) under; sk-d is a
    /// server sea map, which first-run seeding switches on.</summary>
    private static string NameOf(string id) =>
        BuiltInCharts.All.FirstOrDefault(b => b.Identifier == id)?.Name
        ?? (id == "sk-d" ? "Bahamas sea map" : id);

    private static SignalkChart ServerChart(string id, int revision) => new()
    {
        Identifier = id,
        Name = BuiltInCharts.IsBuiltIn(id) ? id : NameOf(id),
        TilemapUrl = $"http://pi/{id}/r{revision}/{{z}}/{{x}}/{{y}}",
    };

    private static string[] Some(Random rng, IEnumerable<string> ids) =>
        [.. ids.Where(_ => rng.NextDouble() < 0.5)];

    private sealed record RunResult(int GaveUp);

    /// <summary>One run. Every fourth seed refuses most JS calls, so the
    /// retries run out and give-ups occur; every odd seed has slow
    /// storage; every third seed is a first run: nothing saved, and the
    /// defaults seeded once the first list's restore has finished, as on
    /// the Map page, so nothing else pushes the order for the seed.</summary>
    private static async Task<RunResult> RunAsync(int seed)
    {
        var rng = new Random(seed);
        var latency = new Latency(rng) { StorageHoldRate = seed % 2 == 1 ? 0.8 : 0.35 };
        var js = new ModelJs(rng, latency) { FailRate = seed % 4 == 0 ? 0.7 : 0.2 };
        var time = new TimerAwareFakeTimeProvider(TestClock.FixedUtcNow);
        var errors = new List<(string Name, string Message)>();

        // The helm's choices, as the model sees them.
        bool firstRun = seed % 3 == 2;
        var wanted = new HashSet<string>(firstRun ? [] : Some(rng, AllIds), StringComparer.Ordinal);
        var quickBar = new HashSet<string>(firstRun ? [] : wanted.Concat(Some(rng, AllIds)), StringComparer.Ordinal);
        var settings = new SavedCharts(wanted, quickBar, latency) { ChartsSeeded = !firstRun };
        var ctrl = new ChartLayerController(js, settings, new FakeSettings(), time,
            NullLogger<ChartLayerController>.Instance, (n, m) => errors.Add((n, m)), (_, _) => { });

        var revisions = ServerIds.ToDictionary(id => id, _ => 0);
        List<SignalkChart> listed = [];
        var calls = new List<Task>();

        void Deliver(List<SignalkChart> list)
        {
            foreach (var id in wanted)
                if (list.Exists(c => c.Identifier == id)) quickBar.Add(id);
            calls.Add(ctrl.RestoreAsync(list));
        }

        void TakeList()
        {
            listed = [.. BuiltInCharts.All];
            foreach (var id in ServerIds)
            {
                if (rng.NextDouble() < 0.3) revisions[id]++;
                if (rng.NextDouble() < 0.75) listed.Add(ServerChart(id, revisions[id]));
            }
            // A chart source that publishes its own "osm" now and then.
            if (rng.NextDouble() < 0.15) listed.Add(ServerChart(BuiltInCharts.OsmIdentifier, 99));
            Deliver(listed);
        }

        TakeList();
        if (firstRun)
        {
            var firstRestore = calls[^1];
            while (!firstRestore.IsCompleted && latency.Held.Count > 0)
            {
                latency.ReleaseOne(0);
                await Task.Yield();
            }
            await firstRestore.WaitAsync(TimeSpan.FromSeconds(10));
            foreach (var chart in listed.Where(ChartLayerController.IsSeedDefault))
            {
                wanted.Add(chart.Identifier);
                quickBar.Add(chart.Identifier);
            }
            calls.Add(ctrl.SeedDefaultsOnceAsync(listed));
            // (Not while a refused order push is unresolved: the stack may
            // lag until the retry or the next save; the end checks it.)
            if (latency.Held.Count == 0 && ctrl.WhenIdleAsync().IsCompleted && !js.PushRefused)
                await AssertStackInSavedOrder(js, settings, ctrl);
        }
        for (int step = 0; step < StepsPerRun; step++)
        {
            double pick = rng.NextDouble();
            var chart = listed[rng.Next(listed.Count)];
            var id = chart.Identifier;
            if (pick < 0.2)
            {
                // Chip tap: on gives the chart a chip, off keeps it.
                bool on = !ctrl.EnabledCharts.Contains(id) || rng.NextDouble() < 0.2;
                if (on) { wanted.Add(id); quickBar.Add(id); } else wanted.Remove(id);
                calls.Add(ctrl.ToggleAsync(chart, on));
            }
            else if (pick < 0.4)
            {
                // Layers tick / untick.
                bool tick = rng.NextDouble() < 0.5;
                if (tick) { wanted.Add(id); quickBar.Add(id); }
                else { wanted.Remove(id); quickBar.Remove(id); }
                calls.Add(ctrl.ToggleQuickBarAsync(chart, tick));
            }
            else if (pick < 0.55)
            {
                TakeList();
            }
            else if (pick < 0.8 && latency.Held.Count > 0)
            {
                latency.ReleaseOne(rng.Next(latency.Held.Count));
            }
            else
            {
                time.Advance(TimeSpan.FromMilliseconds(rng.Next(200, 6000)));
            }

            // Whenever nothing is in flight, the stack is in the saved
            // order: a layer added since the last push, or an order slot
            // saved after it, would show here at once.
            // (Not while a refused order push is unresolved: the stack may
            // lag until the retry or the next save; the end checks it.)
            if (latency.Held.Count == 0 && ctrl.WhenIdleAsync().IsCompleted && !js.PushRefused)
                await AssertStackInSavedOrder(js, settings, ctrl);
        }

        // A harsh seed keeps refusing while the clock runs past every retry
        // wait, so loops give up.
        if (seed % 4 == 0)
        {
            for (int i = 0; i < 3; i++)
            {
                while (latency.Held.Count > 0) latency.ReleaseOne(0);
                time.Advance(TimeSpan.FromSeconds(15));
                await Task.Yield();
            }
        }

        // Quiescence: JS stops refusing, every held answer arrives and the
        // retry waits run out.
        js.FailRate = 0;
        latency.HoldRate = 0;
        latency.StorageHoldRate = 0;
        await SettleAsync(latency, time, ctrl);

        // Every layer still out of line belongs to a loop that gave up, and
        // the helm was told about that chart.
        var expected = Expected(listed, wanted);
        foreach (var id in AllIds)
        {
            bool inLine = expected.TryGetValue(id, out var url)
                ? js.Layers.TryGetValue(id, out var shown) && shown == url
                : !js.Layers.ContainsKey(id);
            if (inLine) continue;
            string name = NameOf(id);
            await Assert.That(ctrl.GaveUp.Contains(id)).IsTrue();
            await Assert.That(errors.Exists(e => e.Message.StartsWith("still could not", StringComparison.Ordinal)
                && e.Name.Split([", ", " and "], StringSplitOptions.None).Contains(name))).IsTrue();
        }
        int gaveUp = ctrl.GaveUp.Count;

        // The next kick (here one more delivery of the list) retries them.
        Deliver(listed);
        await SettleAsync(latency, time, ctrl);
        await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(js.Layers).IsEquivalentTo(expected);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(expected.Keys);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(wanted);
        await Assert.That(settings.ChartsSeeded).IsTrue();
        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(quickBar);
        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(quickBar);
        // Every drawn chart is listed (a Layers row) and has a chip.
        foreach (var drawn in ctrl.EnabledCharts)
        {
            await Assert.That(listed.Exists(c => c.Identifier == drawn)).IsTrue();
            await Assert.That(ctrl.QuickBarCharts.Contains(drawn)).IsTrue();
        }
        await AssertStackInSavedOrder(js, settings, ctrl);
        return new RunResult(gaveUp);
    }

    /// <summary>The last order push came after the last add and ranks the
    /// drawn charts as the saved order does.</summary>
    private static async Task AssertStackInSavedOrder(ModelJs js, SavedCharts settings, ChartLayerController ctrl)
    {
        if (js.LastAddSeq == 0) return;
        await Assert.That(js.LastPushSeq).IsGreaterThan(js.LastAddSeq);
        var drawn = ctrl.EnabledCharts;
        await Assert.That(js.LastPush.Where(drawn.Contains)).IsEquivalentTo(
            settings.ChartOrder.Where(drawn.Contains), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        foreach (var id in drawn)
            await Assert.That(js.LastPush).Contains(id);
    }

    /// <summary>Layers the helm's choices call for: wanted and listed, at
    /// the listed descriptor's URL (the built-in's for a reserved id).</summary>
    private static Dictionary<string, string> Expected(List<SignalkChart> listed, HashSet<string> wanted) =>
        listed
            .GroupBy(c => c.Identifier)
            .Select(g => g.First())
            .Where(c => wanted.Contains(c.Identifier))
            .ToDictionary(c => c.Identifier, c => BuiltInCharts.IsBuiltIn(c.Identifier)
                ? BuiltInCharts.All.First(b => b.Identifier == c.Identifier).GetTileUrl()!
                : c.GetTileUrl()!);

    private static async Task SettleAsync(Latency latency, TimerAwareFakeTimeProvider time, ChartLayerController ctrl)
    {
        for (int i = 0; i < 50; i++)
        {
            while (latency.Held.Count > 0) latency.ReleaseOne(0);
            var idle = ctrl.WhenIdleAsync();
            // Past every retry wait and toast window before calling it idle.
            time.Advance(TimeSpan.FromSeconds(15));
            await Task.Yield();
            if (idle.IsCompleted && ctrl.WhenIdleAsync().IsCompleted && latency.Held.Count == 0) return;
        }
        throw new InvalidOperationException("The controller never went idle");
    }

    [Test]
    [MethodDataSource(nameof(Seeds))]
    public async Task Controller_Converges_To_The_Helms_Choices(int seed) => await RunAsync(seed);

    [Test]
    public async Task The_Harsh_Seeds_Do_Exercise_Give_Ups()
    {
        // Without give-ups the "every mismatch was given up loudly" check
        // above would never run.
        int gaveUp = 0;
        foreach (var seed in Seeds().Where(s => s % 4 == 0))
            gaveUp += (await RunAsync(seed)).GaveUp;

        await Assert.That(gaveUp).IsGreaterThan(0);
    }

    public static IEnumerable<int> Seeds() => Enumerable.Range(0x0C4A_0000, Runs);
}
