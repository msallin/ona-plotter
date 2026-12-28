using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Seeded interleaving fuzz of <see cref="ChartLayerController"/>: chip
/// taps, Layers ticks and unticks, chart-list changes with descriptor
/// revisions (and a server chart claiming a built-in id), layer calls that
/// throw, and settings writes that answer late, all overlapping. A model of
/// the helm tracks the choices; at quiescence the controller must agree
/// with it, but for the layers it said it could not draw, and a tap brings
/// those in line. A second run
/// adds a chart whose descriptor flips between a vector and a raster one
/// (taps on it refused, its saved id kept), the vector base map getting and
/// losing its tile address in the raster one's place, and saved charts removed from their
/// row. Every run checks that the map never gets a chart Ona can't draw.
/// Seeded: a failure reproduces by its seed.
/// </summary>
public class ChartLayerControllerFuzzTests
{
    /// <summary>200 seeds by default (about a second); CI runs 600 through
    /// <c>ONA_FUZZ_SEEDS</c>. The default range must keep first-run and
    /// slow-storage seeds (see <see cref="RunAsync"/>).</summary>
    private static readonly int Runs =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int runs) && runs > 0 ? runs : 200;
    private const int StepsPerRun = 80;

    private static readonly string[] ServerIds = ["sk-a", "sk-b", "sk-c", "sk-d"];

    /// <summary>A server chart listed as vector tiles on even revisions and
    /// as raster on odd ones (a provider fixing its metadata, and breaking
    /// it again). Named as a sea map, so first-run seeding meets it too.</summary>
    private const string FlippingId = "sk-v";

    /// <summary>Settings writes whose answer the test holds back until it
    /// releases them.</summary>
    private sealed class Latency(Random rng)
    {
        public readonly List<TaskCompletionSource> Held = [];
        public double HoldRate { get; set; }

        public Task Answer()
        {
            if (rng.NextDouble() >= HoldRate) return Task.CompletedTask;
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

    /// <summary>The map as the controller sees it: a layer per id, added or
    /// removed at the call, or the call throws. Records the order of adds
    /// and order pushes so the test can check the stack ends in the saved
    /// order.</summary>
    private sealed class ModelCharts(Random rng) : IChartLayers
    {
        public IReadOnlyList<DepthShade> DepthShades => [];
        public event Action? DepthShadesChanged { add { } remove { } }
        public ChartFilterLimits BaseFilterLimits => ChartFilterLimits.None;
        public OnaPlotter.Engine.Render.ChartThemeKind Look => OnaPlotter.Engine.Render.ChartThemeKind.Dark;

        public readonly Dictionary<string, string> Layers = new(StringComparer.Ordinal);
        public double FailRate { get; set; }
        /// <summary>Every call, and the ones that threw.</summary>
        public int Calls { get; private set; }
        public int FailedLayerCalls { get; private set; }
        public int FailedPushes { get; private set; }
        public int LastAddSeq { get; private set; }
        public int LastPushSeq { get; private set; }
        public string[] LastPush { get; private set; } = [];
        /// <summary>Adds of a vector descriptor: must stay 0.</summary>
        public int UndrawableAdds { get; private set; }
        private int _seq;

        private bool Fails()
        {
            Calls++;
            return rng.NextDouble() < FailRate;
        }

        private void LayerCall(string what)
        {
            if (!Fails()) return;
            FailedLayerCalls++;
            throw new InvalidOperationException(what);
        }

        public void AddChartLayer(ChartSource source)
        {
            if (source.TileUrl.EndsWith(".pbf", StringComparison.Ordinal) != source.VectorStyle is not null) UndrawableAdds++;
            LayerCall("add failed");
            Layers.TryAdd(source.Id, source.TileUrl);
            LastAddSeq = ++_seq;
        }

        public void RemoveChartLayer(string id, string? coveredBy = null)
        {
            LayerCall("remove failed");
            Layers.Remove(id);
        }

        /// <summary>True from an order push that threw until one is taken:
        /// the stack may lag the saved order meanwhile.</summary>
        public bool PushFailed { get; private set; }

        public void SetChartLayerOrder(string[] orderedIds)
        {
            PushFailed = Fails();
            if (PushFailed)
            {
                FailedPushes++;
                throw new InvalidOperationException("order failed");
            }
            LastPush = orderedIds;
            LastPushSeq = ++_seq;
        }

        public void SetChartFilter(ChartFilter filter) { }
        public void SetUnits(UnitSystem units) =>
            throw new InvalidOperationException("the display settings push the units, not ChartLayerController");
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
        public IReadOnlyList<string> ChartOrder => _order;
        public Task MarkChartsSeededAsync() { ChartsSeeded = true; return latency.Answer(); }
        public Task SetEnabledChartsAsync(IEnumerable<string> ids) { _enabled = new(ids, StringComparer.Ordinal); return latency.Answer(); }
        public Task SetEnabledRoutesAsync(IEnumerable<string> ids) => Task.CompletedTask;
        public Task SetQuickBarChartsAsync(IEnumerable<string> ids) { _quickBar = new(ids, StringComparer.Ordinal); return latency.Answer(); }
        public Task SetChartOrderAsync(IEnumerable<string> ids) { _order = ids.ToList(); return latency.Answer(); }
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

    private static readonly SignalkChart VectorBaseWaiting = BuiltInCharts.VectorBase(null);

    /// <summary>The vector base map is to be drawn instead of the raster
    /// one.</summary>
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

    private sealed record RunResult(int OutOfLine, int Refused);

    /// <summary>One run. In every fourth seed most layer calls throw; every
    /// odd seed has slow storage; every third seed is a first run: nothing saved, and the
    /// defaults seeded once the first list's restore has finished, as on
    /// the Map page, so nothing else pushes the order for the seed.
    /// <paramref name="hostile"/> adds what the second run has (class
    /// summary), drawn from its own generator, so the plain run's stream
    /// stays as it is.</summary>
    private static async Task<RunResult> RunAsync(int seed, bool hostile)
    {
        string[] serverIds = hostile ? [.. ServerIds, FlippingId] : ServerIds;
        string[] allIds = [BuiltInCharts.OsmIdentifier, BuiltInCharts.OpenSeaMapIdentifier, .. serverIds, .. hostile ? [VectorBase.Identifier] : (string[])[]];
        var hostileRng = new Random(seed ^ 0x5EED);
        var rng = new Random(seed);
        var latency = new Latency(rng) { HoldRate = seed % 2 == 1 ? 0.8 : 0.35 };
        var map = new ModelCharts(rng) { FailRate = seed % 4 == 0 ? 0.7 : 0.2 };
        var errors = new List<(string Name, string Message)>();
        bool? vectorBaseWanted = null;

        // The helm's choices, as the model sees them.
        bool firstRun = seed % 3 == 2;
        var wanted = new HashSet<string>(firstRun ? [] : Some(rng, allIds), StringComparer.Ordinal);
        var quickBar = new HashSet<string>(firstRun ? [] : wanted.Concat(Some(rng, allIds)), StringComparer.Ordinal);
        var settings = new SavedCharts(wanted, quickBar, latency) { ChartsSeeded = !firstRun };
        var ctrl = new ChartLayerController(
            new FakeMapLayers(MapLayers.Silent with { Charts = map }), settings, new FakeSettings(),
            NullLogger<ChartLayerController>.Instance, (n, m) => errors.Add((n, m)), (_, _) => { },
            wantedNow => vectorBaseWanted = wantedNow);

        var revisions = serverIds.ToDictionary(id => id, _ => 0);
        List<SignalkChart> listed = [];
        var calls = new List<Task>();

        async Task AssertStackWhenNothingIsInFlight()
        {
            // An order slot saved after its layer was added, say, would show
            // here at once. (Not after a push that threw: the end checks it.)
            if (latency.Held.Count == 0 && !map.PushFailed)
                await AssertStackInSavedOrder(map, settings, ctrl);
        }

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
            if (hostile) listed.Add(hostileRng.NextDouble() < 0.6 ? VectorBase : VectorBaseWaiting);
            Deliver(listed);
        }

        // Switched on, a chart gets a chip; the raster base map also takes the
        // vector one's place, drawn or waiting.
        void SwitchOn(string id)
        {
            wanted.Add(id);
            quickBar.Add(id);
            if (id == BuiltInCharts.OsmIdentifier) wanted.Remove(VectorBase.Identifier);
        }

        TakeList();
        if (firstRun)
        {
            var firstRestore = calls[^1];
            while (latency.Held.Count > 0) latency.ReleaseOne(0);
            await firstRestore.WaitAsync(TimeSpan.FromSeconds(10));
            foreach (var chart in listed.Where(ChartLayerController.IsSeedDefault))
            {
                wanted.Add(chart.Identifier);
                quickBar.Add(chart.Identifier);
            }
            calls.Add(ctrl.SeedDefaultsOnceAsync(listed));
            await AssertStackWhenNothingIsInFlight();
        }
        for (int step = 0; step < StepsPerRun; step++)
        {
            double pick = rng.NextDouble();
            var chart = listed[rng.Next(listed.Count)];
            var id = chart.Identifier;
            if (hostile && hostileRng.NextDouble() < 0.03 && ctrl.SavedNotDrawn is { Count: > 0 } rows)
            {
                // The helm removes a "saved, not drawn" row.
                var row = rows[hostileRng.Next(rows.Count)];
                wanted.Remove(row.Id);
                quickBar.Remove(row.Id);
                calls.Add(ctrl.RemoveSavedAsync(row.Id));
            }
            if (pick < 0.25)
            {
                // Chip tap: on gives the chart a chip, off keeps it; on is
                // refused, changing nothing, for a chart Ona can't draw.
                bool on = !ctrl.EnabledCharts.Contains(id) || rng.NextDouble() < 0.2;
                if (on && chart.IsRenderable) SwitchOn(id);
                else if (!on) wanted.Remove(id);
                calls.Add(ctrl.ToggleAsync(chart, on));
            }
            else if (pick < 0.5)
            {
                // Layers tick / untick (a tick refused like a chip on).
                bool tick = rng.NextDouble() < 0.5;
                if (tick && chart.IsRenderable) SwitchOn(id);
                else if (!tick) { wanted.Remove(id); quickBar.Remove(id); }
                calls.Add(ctrl.ToggleQuickBarAsync(chart, tick));
            }
            else if (pick < 0.7)
            {
                TakeList();
            }
            else if (latency.Held.Count > 0)
            {
                latency.ReleaseOne(rng.Next(latency.Held.Count));
            }
            await AssertStackWhenNothingIsInFlight();
        }

        // Quiescence: no call throws any more and every held answer arrives.
        map.FailRate = 0;
        latency.HoldRate = 0;
        while (latency.Held.Count > 0) latency.ReleaseOne(0);
        await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10));

        // Every call that threw was told of, once.
        await Assert.That(errors.Where(e => e.Message.StartsWith("could not", StringComparison.Ordinal) && e.Name != "stack")
            .Sum(e => NamesIn(e.Name).Length)).IsEqualTo(map.FailedLayerCalls);
        await Assert.That(errors.Count(e => e.Name == "stack")).IsEqualTo(map.FailedPushes);

        // The same list again calls nothing, though layers are out of line.
        int callsMade = map.Calls;
        await ctrl.RestoreAsync(listed);
        await Assert.That(map.Calls).IsEqualTo(callsMade);

        // Each of those was told of by its chart's name, and a tap brings it
        // in line: on, or off for one that is still drawn.
        var expected = Expected(listed, wanted, map);
        var outOfLine = allIds.Where(id => map.Layers.GetValueOrDefault(id) != expected.GetValueOrDefault(id)).ToList();
        async Task TapAsync(string id, bool on)
        {
            if (on) SwitchOn(id);
            else wanted.Remove(id);
            await ctrl.ToggleAsync(FirstListed(listed, id) ?? ServerChart(id, revisions.GetValueOrDefault(id)), on);
        }
        foreach (var id in outOfLine)
        {
            await Assert.That(errors.Exists(e => e.Message.StartsWith("could not", StringComparison.Ordinal)
                && NamesIn(e.Name).Contains(NameOf(id)))).IsTrue();
            if (map.Layers.ContainsKey(id)) await TapAsync(id, on: false);
            if (expected.ContainsKey(id)) await TapAsync(id, on: true);
        }
        // An order the chart did not take goes out with the next new layer.
        if (map.PushFailed && ctrl.EnabledCharts.FirstOrDefault() is { } drawnId)
        {
            await TapAsync(drawnId, on: false);
            await TapAsync(drawnId, on: true);
        }
        expected = Expected(listed, wanted, map);

        await Assert.That(map.Layers).IsEquivalentTo(expected);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(expected.Keys);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(wanted);
        await Assert.That(vectorBaseWanted).IsEqualTo(wanted.Contains(VectorBase.Identifier));
        await Assert.That(settings.ChartsSeeded).IsTrue();
        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(quickBar);
        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(quickBar);
        // Every drawn chart is listed (a Layers row) and has a chip.
        foreach (var drawn in ctrl.EnabledCharts)
        {
            await Assert.That(listed.Exists(c => c.Identifier == drawn)).IsTrue();
            await Assert.That(ctrl.QuickBarCharts.Contains(drawn)).IsTrue();
        }
        await AssertStackInSavedOrder(map, settings, ctrl);
        await Assert.That(map.UndrawableAdds).IsEqualTo(0);
        // The rows to remove are exactly the saved charts that can't be
        // drawn now; the raster base map is only out of sight below the vector one.
        await Assert.That(ctrl.SavedNotDrawn.Select(r => r.Id))
            .IsEquivalentTo(wanted.Where(id => !expected.ContainsKey(id) && id != BuiltInCharts.OsmIdentifier));
        // Every refusal named the chart Ona can't draw.
        foreach (var error in errors.Where(e => e.Message == "only S-57 vector charts are supported"))
            await Assert.That(error.Name).IsEqualTo(NameOf(FlippingId));
        return new RunResult(outOfLine.Count, errors.Count(e => e.Message == "only S-57 vector charts are supported"));
    }

    /// <summary>The last order push came after the last add and ranks the
    /// drawn charts as the saved order does.</summary>
    private static async Task AssertStackInSavedOrder(ModelCharts map, SavedCharts settings, ChartLayerController ctrl)
    {
        if (ctrl.EnabledCharts.Count == 0) return;
        await Assert.That(map.LastPushSeq).IsGreaterThan(map.LastAddSeq);
        var drawn = ctrl.EnabledCharts;
        await Assert.That(map.LastPush.Where(drawn.Contains)).IsEquivalentTo(
            settings.ChartOrder.Where(drawn.Contains), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        foreach (var id in drawn)
            await Assert.That(map.LastPush).Contains(id);
    }

    /// <summary>Layers the helm's choices call for: wanted, listed and a
    /// kind Ona draws, at the listed descriptor's URL (the built-in's for a
    /// reserved id), and not the raster base map while the vector one is
    /// drawn in its place.</summary>
    private static Dictionary<string, string> Expected(List<SignalkChart> listed, HashSet<string> wanted, ModelCharts map) =>
        listed
            .GroupBy(c => c.Identifier)
            .Select(g => g.First())
            .Where(c => wanted.Contains(c.Identifier) && c.IsRenderable && c.GetTileUrl() is not null)
            .Where(c => c.Identifier != BuiltInCharts.OsmIdentifier || !VectorBaseTakesOver(listed, wanted) || !map.Layers.ContainsKey(VectorBase.Identifier))
            .ToDictionary(c => c.Identifier, c => (BuiltInCharts.All.FirstOrDefault(b => b.Identifier == c.Identifier) ?? c).GetTileUrl()!);

    /// <summary>The charts a toast names ("a, b and c").</summary>
    private static string[] NamesIn(string who) => who.Split([", ", " and "], StringSplitOptions.None);

    [Test]
    [MethodDataSource(nameof(Seeds))]
    public async Task Controller_Converges_To_The_Helms_Choices(int seed) => await RunAsync(seed, hostile: false);

    [Test]
    [MethodDataSource(nameof(HostileSeeds))]
    public async Task Controller_Converges_With_Refused_Charts(int seed) =>
        await RunAsync(seed, hostile: true);

    [Test]
    public async Task The_Harsh_Seeds_Do_Leave_Layers_Out_Of_Line()
    {
        // Without them the "told of, and a tap brings it in line" checks
        // above would never run.
        int outOfLine = 0;
        foreach (var seed in Seeds().Where(s => s % 4 == 0).Take(50))
            outOfLine += (await RunAsync(seed, hostile: false)).OutOfLine;

        await Assert.That(outOfLine).IsGreaterThan(0);
    }

    [Test]
    public async Task The_Hostile_Seeds_Do_Refuse_Charts()
    {
        int refused = 0;
        foreach (var seed in HostileSeeds().Take(50))
            refused += (await RunAsync(seed, hostile: true)).Refused;

        await Assert.That(refused).IsGreaterThan(0);
    }

    public static IEnumerable<int> Seeds() => Enumerable.Range(0x0C4A_0000, Runs);

    public static IEnumerable<int> HostileSeeds() => Enumerable.Range(0x0C4B_0000, Runs);
}
