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
/// it. A second run adds a chart whose descriptor flips between a vector
/// and a raster one (taps on it refused, its saved id kept), the vector base
/// map coming and going in the raster one's place, and engine
/// resets that drop every layer. Every run checks that JS never gets a
/// chart Ona can't draw and never has two calls out for one id. Seeded: a
/// failure reproduces by its seed.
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

    /// <summary>A server chart listed as vector tiles on even revisions and
    /// as raster on odd ones (a provider fixing its metadata, and breaking
    /// it again). Named as a sea map, so first-run seeding meets it too.</summary>
    private const string FlippingId = "sk-v";

    /// <summary>What a run adds to the plain interleavings.</summary>
    private sealed record RunOptions(bool Flipping, bool Resets)
    {
        public static readonly RunOptions Plain = new(false, false);
        public static readonly RunOptions Hostile = new(true, true);
    }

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

    /// <summary>The chart as the controller sees it: a layer per id, added or
    /// removed when called, its answer immediate or held, or refused before
    /// any effect. Records the order of adds and order pushes so the test can
    /// check the stack ends in the saved order.</summary>
    private sealed class ModelJs(Random rng, Latency latency) : IMapOverlaysJs
    {
        public readonly Dictionary<string, string> Layers = new(StringComparer.Ordinal);
        public double FailRate { get; set; } = 0.2;
        public int LastAddSeq { get; private set; }
        public int LastPushSeq { get; private set; }
        public string[] LastPush { get; private set; } = [];
        /// <summary>Adds of a vector descriptor, and calls made for an id
        /// whose previous call had not answered yet: both must stay 0.</summary>
        public int UndrawableAdds { get; private set; }
        public int Overlaps { get; private set; }
        private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
        private int _seq;

        /// <summary>The hostile run's generator: when set, a held answer
        /// may take effect only when it lands (after a reset that is the
        /// new engine taking it) or be refused when it lands (the engine
        /// that went refusing it). Null keeps the plain run's behaviour.</summary>
        public Random? Hostile { get; set; }

        private Task Answer(string id, Action effect, string what)
        {
            Latency.Check();
            if (!_inFlight.Add(id)) Overlaps++;
            if (rng.NextDouble() < FailRate)
            {
                _inFlight.Remove(id);
                return Task.FromException(new Microsoft.JSInterop.JSException($"{what} refused"));
            }
            var answer = latency.Answer();
            if (!answer.IsCompleted && Hostile is { } hostile)
            {
                bool refusedLate = hostile.NextDouble() < 0.15;
                if (refusedLate || hostile.NextDouble() < 0.3)
                {
                    var landed = new TaskCompletionSource();
                    _ = answer.ContinueWith(_ =>
                    {
                        _inFlight.Remove(id);
                        if (refusedLate)
                        {
                            landed.SetException(new Microsoft.JSInterop.JSException($"{what} refused late"));
                            return;
                        }
                        effect();
                        landed.SetResult();
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    return landed.Task;
                }
            }
            effect();
            if (answer.IsCompleted)
            {
                _inFlight.Remove(id);
                return answer;
            }
            // Registered before the controller awaits the same task, so it
            // runs first when the answer lands and the timing of the
            // controller's own continuation is unchanged.
            _ = answer.ContinueWith(_ => _inFlight.Remove(id), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return answer;
        }

        public Task AddChartLayerAsync(string id, string tileUrl, int minZoom, int maxZoom, double opacity,
            double[]? bounds, int upscaleLevels, string attribution, bool overlay, string? vectorStyle = null)
        {
            if (tileUrl.EndsWith(".pbf", StringComparison.Ordinal) != vectorStyle is not null) UndrawableAdds++;
            return Answer(id, () => { Layers.TryAdd(id, tileUrl); LastAddSeq = ++_seq; }, "add");
        }

        public Task RemoveChartLayerAsync(string id) => Answer(id, () => Layers.Remove(id), "remove");

        /// <summary>The engine lost its state: no layers, no order.</summary>
        public void Lose()
        {
            Layers.Clear();
            LastPush = [];
        }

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
        ?? id switch
        {
            "sk-d" => "Bahamas sea map",
            FlippingId => "Vector sea map",
            BuiltInCharts.OsmVectorIdentifier => VectorBase.Name,
            _ => id,
        };

    private static readonly SignalkChart VectorBase = BuiltInCharts.VectorBase("https://tiles.example/{z}/{x}/{y}.pbf");

    /// <summary>The vector base map is drawn instead of the raster one.</summary>
    private static bool VectorBaseTakesOver(List<SignalkChart> listed, HashSet<string> wanted) =>
        wanted.Contains(VectorBase.Identifier) && listed.Contains(VectorBase);

    private static SignalkChart ServerChart(string id, int revision)
    {
        bool vector = id == FlippingId && revision % 2 == 0;
        return new()
        {
            Identifier = id,
            Name = BuiltInCharts.IsBuiltIn(id) ? id : NameOf(id),
            TilemapUrl = $"http://pi/{id}/r{revision}/{{z}}/{{x}}/{{y}}" + (vector ? ".pbf" : ""),
            Format = vector ? "pbf" : null,
        };
    }

    /// <summary>The descriptor the controller goes by for an id: the first
    /// one listed (the built-ins come first and own their ids).</summary>
    private static SignalkChart? FirstListed(List<SignalkChart> list, string id) =>
        list.Find(c => c.Identifier == id);

    private static string[] Some(Random rng, IEnumerable<string> ids) =>
        [.. ids.Where(_ => rng.NextDouble() < 0.5)];

    private sealed record RunResult(int GaveUp, int Refused, int Resets);

    /// <summary>One run. Every fourth seed refuses most JS calls, so the
    /// retries run out and give-ups occur; every odd seed has slow
    /// storage; every third seed is a first run: nothing saved, and the
    /// defaults seeded once the first list's restore has finished, as on
    /// the Map page, so nothing else pushes the order for the seed.
    /// <paramref name="options"/> adds the flipping chart and engine
    /// resets; the resets draw from their own generator, so the plain
    /// run's stream (and its pinned seeds) stays as it is.</summary>
    private static async Task<RunResult> RunAsync(int seed, RunOptions options)
    {
        string[] serverIds = options.Flipping ? [.. ServerIds, FlippingId] : ServerIds;
        string[] allIds = [BuiltInCharts.OsmIdentifier, BuiltInCharts.OpenSeaMapIdentifier, .. serverIds, .. options.Flipping ? [VectorBase.Identifier] : (string[])[]];
        var resets = new Random(seed ^ 0x5EED);
        int resetCount = 0;
        var rng = new Random(seed);
        var latency = new Latency(rng) { StorageHoldRate = seed % 2 == 1 ? 0.8 : 0.35 };
        var js = new ModelJs(rng, latency)
        {
            FailRate = seed % 4 == 0 ? 0.7 : 0.2,
            Hostile = options.Resets ? resets : null,
        };
        var time = new TimerAwareFakeTimeProvider(TestClock.FixedUtcNow);
        var errors = new List<(string Name, string Message)>();

        // The helm's choices, as the model sees them.
        bool firstRun = seed % 3 == 2;
        var wanted = new HashSet<string>(firstRun ? [] : Some(rng, allIds), StringComparer.Ordinal);
        var quickBar = new HashSet<string>(firstRun ? [] : wanted.Concat(Some(rng, allIds)), StringComparer.Ordinal);
        var settings = new SavedCharts(wanted, quickBar, latency) { ChartsSeeded = !firstRun };
        var ctrl = new ChartLayerController(js, settings, new FakeSettings(), time,
            NullLogger<ChartLayerController>.Instance, (n, m) => errors.Add((n, m)), (_, _) => { });

        var revisions = serverIds.ToDictionary(id => id, _ => 0);
        List<SignalkChart> listed = [];
        var calls = new List<Task>();

        // A listed chart that Ona can draw gets a chip once it is wanted.
        void Deliver(List<SignalkChart> list)
        {
            foreach (var id in wanted)
                if (FirstListed(list, id) is { IsRenderable: true }) quickBar.Add(id);
            calls.Add(ctrl.RestoreAsync(list));
        }

        void TakeList()
        {
            listed = [.. BuiltInCharts.All];
            foreach (var id in serverIds)
            {
                if (rng.NextDouble() < 0.3) revisions[id]++;
                if (rng.NextDouble() < 0.75) listed.Add(ServerChart(id, revisions[id]));
            }
            // A chart source that publishes its own "osm" now and then.
            if (rng.NextDouble() < 0.15) listed.Add(ServerChart(BuiltInCharts.OsmIdentifier, 99));
            if (options.Flipping && resets.NextDouble() < 0.6) listed.Add(VectorBase);
            Deliver(listed);
        }

        // Switched on, a chart gets a chip; the raster base map also takes the
        // vector one's place.
        void SwitchOn(string id)
        {
            wanted.Add(id);
            quickBar.Add(id);
            if (id == BuiltInCharts.OsmIdentifier && VectorBaseTakesOver(listed, wanted)) wanted.Remove(VectorBase.Identifier);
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
            if (options.Resets && resets.NextDouble() < 0.03 && ctrl.SavedNotDrawn is { Count: > 0 } rows)
            {
                // The helm removes a "saved, not drawn" row.
                var row = rows[resets.Next(rows.Count)];
                wanted.Remove(row.Id);
                quickBar.Remove(row.Id);
                calls.Add(ctrl.RemoveSavedAsync(row.Id));
            }
            if (options.Resets && resets.NextDouble() < 0.04)
            {
                // The engine loses every layer and the page resets the
                // controller, whatever is in flight.
                js.Lose();
                calls.Add(ctrl.ResetAsync());
                resetCount++;
            }
            if (pick < 0.2)
            {
                // Chip tap: on gives the chart a chip, off keeps it; on is
                // refused, changing nothing, for a chart Ona can't draw.
                bool on = !ctrl.EnabledCharts.Contains(id) || rng.NextDouble() < 0.2;
                if (on && chart.IsRenderable) SwitchOn(id);
                else if (!on) wanted.Remove(id);
                calls.Add(ctrl.ToggleAsync(chart, on));
            }
            else if (pick < 0.4)
            {
                // Layers tick / untick (a tick refused like a chip on).
                bool tick = rng.NextDouble() < 0.5;
                if (tick && chart.IsRenderable) SwitchOn(id);
                else if (!tick) { wanted.Remove(id); quickBar.Remove(id); }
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
        foreach (var id in allIds)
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
        await Assert.That(js.UndrawableAdds).IsEqualTo(0);
        // The rows to remove are exactly the saved charts that can't be
        // drawn now; the built-in ones have nothing to say there.
        await Assert.That(ctrl.SavedNotDrawn.Select(r => r.Id))
            .IsEquivalentTo(wanted.Where(id => !expected.ContainsKey(id) && !BuiltInCharts.IsBuiltIn(id)));
        await Assert.That(js.Overlaps).IsEqualTo(0);
        // Every refusal named the chart Ona can't draw.
        foreach (var error in errors.Where(e => e.Message == "vector charts are not supported yet"))
            await Assert.That(error.Name).IsEqualTo(NameOf(FlippingId));
        return new RunResult(gaveUp, errors.Count(e => e.Message == "vector charts are not supported yet"), resetCount);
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

    /// <summary>Layers the helm's choices call for: wanted, listed and a
    /// kind Ona draws, at the listed descriptor's URL (the built-in's for a
    /// reserved id), and not the raster base map under the vector one.</summary>
    private static Dictionary<string, string> Expected(List<SignalkChart> listed, HashSet<string> wanted) =>
        listed
            .GroupBy(c => c.Identifier)
            .Select(g => g.First())
            .Where(c => wanted.Contains(c.Identifier) && c.IsRenderable)
            .Where(c => c.Identifier != BuiltInCharts.OsmIdentifier || !VectorBaseTakesOver(listed, wanted))
            .ToDictionary(c => c.Identifier, c => (BuiltInCharts.All.FirstOrDefault(b => b.Identifier == c.Identifier) ?? c).GetTileUrl()!);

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
    public async Task Controller_Converges_To_The_Helms_Choices(int seed) => await RunAsync(seed, RunOptions.Plain);

    [Test]
    [MethodDataSource(nameof(HostileSeeds))]
    public async Task Controller_Converges_With_Refused_Charts_And_Engine_Resets(int seed) =>
        await RunAsync(seed, RunOptions.Hostile);

    [Test]
    public async Task The_Harsh_Seeds_Do_Exercise_Give_Ups()
    {
        // Without give-ups the "every mismatch was given up loudly" check
        // above would never run.
        int gaveUp = 0;
        foreach (var seed in Seeds().Where(s => s % 4 == 0))
            gaveUp += (await RunAsync(seed, RunOptions.Plain)).GaveUp;

        await Assert.That(gaveUp).IsGreaterThan(0);
    }

    [Test]
    public async Task The_Hostile_Seeds_Do_Refuse_Charts_And_Reset_The_Engine()
    {
        // Without refusals and resets the hostile run checks nothing the
        // plain run doesn't.
        int refused = 0, resets = 0;
        foreach (var seed in HostileSeeds().Take(50))
        {
            var run = await RunAsync(seed, RunOptions.Hostile);
            refused += run.Refused;
            resets += run.Resets;
        }

        await Assert.That(refused).IsGreaterThan(0);
        await Assert.That(resets).IsGreaterThan(0);
    }

    public static IEnumerable<int> Seeds() => Enumerable.Range(0x0C4A_0000, Runs);

    public static IEnumerable<int> HostileSeeds() => Enumerable.Range(0x0C4B_0000, Runs);
}
