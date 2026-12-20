using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Seeded interleaving fuzz of <see cref="ChartLayerController"/>: chip
/// taps, Layers ticks and unticks, chart-list changes with descriptor
/// revisions (and a server chart claiming a built-in id), JS calls that
/// answer late or are refused, and the clock moving under the retry
/// waits, all overlapping. A model of the helm tracks the choices; at
/// quiescence the controller must agree with it. Seeded: a failure
/// reproduces by its seed.
/// </summary>
public class ChartLayerControllerFuzzTests
{
    private const int Runs = 60;
    private const int StepsPerRun = 80;

    private static readonly string[] ServerIds = ["sk-a", "sk-b", "sk-c", "sk-d"];
    private static readonly string[] AllIds =
        [BuiltInCharts.OsmIdentifier, BuiltInCharts.OpenSeaMapIdentifier, .. ServerIds];

    /// <summary>JS as the controller sees it: a layer per id, added or
    /// removed when called (as Leaflet does), its answer immediate or held
    /// for the test to release, or refused before any effect.</summary>
    private sealed class ModelJs(Random rng) : IMapOverlaysJs
    {
        public readonly Dictionary<string, string> Layers = new(StringComparer.Ordinal);
        public readonly List<TaskCompletionSource> Held = [];
        public double FailRate { get; set; } = 0.2;
        public double HoldRate { get; set; } = 0.35;

        private Task Answer(Action effect, string what)
        {
            if (rng.NextDouble() < FailRate)
                return Task.FromException(new Microsoft.JSInterop.JSException($"{what} refused"));
            effect();
            if (rng.NextDouble() >= HoldRate) return Task.CompletedTask;
            var held = new TaskCompletionSource();
            Held.Add(held);
            return held.Task;
        }

        public Task AddChartLayerAsync(string id, string tileUrl, int minZoom, int maxZoom, double opacity,
            double[]? bounds, int upscaleLevels, string attribution, bool overlay) =>
            Answer(() => Layers.TryAdd(id, tileUrl), "add");

        public Task RemoveChartLayerAsync(string id) => Answer(() => Layers.Remove(id), "remove");

        public Task SetChartLayerOrderAsync(string[] orderedIds) => Task.CompletedTask;
        public Task SetWeatherOverlayAsync(string tileUrl, double opacity) => Task.CompletedTask;
        public Task SetWeatherOverlayOpacityAsync(double opacity) => Task.CompletedTask;
        public Task ClearWeatherOverlayAsync() => Task.CompletedTask;
        public Task SetColoredTrackAsync(TrackPolylineRun[] runs) => Task.CompletedTask;
        public Task SetServerTrackAsync(double[][] coords, bool clipToBounds) => Task.CompletedTask;
        public Task SetServerTrackClipToBoundsAsync(bool enabled) => Task.CompletedTask;
        public Task ClearServerTrackAsync() => Task.CompletedTask;
        public Task SetChartFilterAsync(string cssFilter) => Task.CompletedTask;

        public void ReleaseOne(int index)
        {
            var held = Held[index];
            Held.RemoveAt(index);
            held.SetResult();
        }
    }

    private sealed class SavedCharts : IChartSettings
    {
        private HashSet<string> _enabled = new(StringComparer.Ordinal);
        private HashSet<string> _quickBar = new(StringComparer.Ordinal);
        private List<string> _order = [];

        public SavedCharts(IEnumerable<string> enabled, IEnumerable<string> quickBar)
        {
            _enabled.UnionWith(enabled);
            _quickBar.UnionWith(quickBar);
        }

        public bool ChartsSeeded => true;
        public IReadOnlySet<string> EnabledChartIds => _enabled;
        public IReadOnlySet<string> EnabledRouteIds => new HashSet<string>();
        public IReadOnlySet<string> QuickBarChartIds => _quickBar;
        public IReadOnlyList<string> ChartOrder => _order;
        public Task MarkChartsSeededAsync() => Task.CompletedTask;
        public Task SetEnabledChartsAsync(IEnumerable<string> ids) { _enabled = new(ids, StringComparer.Ordinal); return Task.CompletedTask; }
        public Task SetEnabledRoutesAsync(IEnumerable<string> ids) => Task.CompletedTask;
        public Task SetQuickBarChartsAsync(IEnumerable<string> ids) { _quickBar = new(ids, StringComparer.Ordinal); return Task.CompletedTask; }
        public Task SetChartOrderAsync(IEnumerable<string> ids) { _order = ids.ToList(); return Task.CompletedTask; }
    }

    private static SignalkChart ServerChart(string id, int revision) => new()
    {
        Identifier = id,
        Name = id,
        TilemapUrl = $"http://pi/{id}/r{revision}/{{z}}/{{x}}/{{y}}",
    };

    private static string[] Some(Random rng, IEnumerable<string> ids) =>
        [.. ids.Where(_ => rng.NextDouble() < 0.5)];

    [Test]
    [MethodDataSource(nameof(Seeds))]
    public async Task Controller_Converges_To_The_Helms_Choices(int seed)
    {
        var rng = new Random(seed);
        var js = new ModelJs(rng);
        var time = new TimerAwareFakeTimeProvider(TestClock.FixedUtcNow);

        // The helm's choices, as the model sees them.
        var wanted = new HashSet<string>(Some(rng, AllIds), StringComparer.Ordinal);
        var quickBar = new HashSet<string>(wanted.Concat(Some(rng, AllIds)), StringComparer.Ordinal);
        var settings = new SavedCharts(wanted, quickBar);
        var ctrl = new ChartLayerController(js, settings, new FakeSettings(), time, (_, _) => { });

        var revisions = ServerIds.ToDictionary(id => id, _ => 0);
        List<SignalkChart> listed = [];
        var calls = new List<Task>();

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
            foreach (var id in wanted)
                if (listed.Exists(c => c.Identifier == id)) quickBar.Add(id);
            calls.Add(ctrl.RestoreAsync(listed));
        }

        TakeList();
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
            else if (pick < 0.8 && js.Held.Count > 0)
            {
                js.ReleaseOne(rng.Next(js.Held.Count));
            }
            else
            {
                time.Advance(TimeSpan.FromMilliseconds(rng.Next(200, 6000)));
            }
        }

        // Quiescence: JS stops refusing, every held answer arrives and the
        // retry waits run out. A loop that gave up after its retries is
        // retried by the next kick, here one more delivery of the list.
        js.FailRate = 0;
        js.HoldRate = 0;
        await Settle(js, time, ctrl);
        calls.Add(ctrl.RestoreAsync(listed));
        foreach (var id in wanted)
            if (listed.Exists(c => c.Identifier == id)) quickBar.Add(id);
        await Settle(js, time, ctrl);
        await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10));

        var expected = listed
            .GroupBy(c => c.Identifier)
            .Select(g => g.First())
            .Where(c => wanted.Contains(c.Identifier))
            .ToDictionary(c => c.Identifier, c => BuiltInCharts.IsBuiltIn(c.Identifier)
                ? BuiltInCharts.All.First(b => b.Identifier == c.Identifier).GetTileUrl()!
                : c.GetTileUrl()!);
        await Assert.That(js.Layers).IsEquivalentTo(expected);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(expected.Keys);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(wanted);
        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(quickBar);
        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(quickBar);
        // Every drawn chart is listed (a Layers row) and has a chip.
        foreach (var drawn in ctrl.EnabledCharts)
        {
            await Assert.That(listed.Exists(c => c.Identifier == drawn)).IsTrue();
            await Assert.That(ctrl.QuickBarCharts.Contains(drawn)).IsTrue();
        }
    }

    private static async Task Settle(ModelJs js, TimerAwareFakeTimeProvider time, ChartLayerController ctrl)
    {
        for (int i = 0; i < 50; i++)
        {
            while (js.Held.Count > 0) js.ReleaseOne(0);
            var idle = ctrl.WhenIdleAsync();
            if (idle.IsCompleted && js.Held.Count == 0) return;
            time.Advance(TimeSpan.FromSeconds(15));
            await Task.Yield();
        }
        throw new InvalidOperationException("The controller never went idle");
    }

    public static IEnumerable<int> Seeds() => Enumerable.Range(0x0C4A_0000, Runs);
}
