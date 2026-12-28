using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the chart enable / restore / quick-bar / reorder lifecycle.
/// The restore tests guard the helm's saved choice across a boot with
/// the Signal K server offline and across reloads; the reorder +
/// ApplyOrder bits guard the up/down arrows against a stale order.
/// </summary>
public class ChartLayerControllerTests
{
    private sealed class FakeCharts : IChartLayers
    {
        public IReadOnlyList<DepthShade> DepthShades => [];
        public event Action? DepthShadesChanged { add { } remove { } }
        public ChartFilterLimits BaseFilterLimits => ChartFilterLimits.None;
        public OnaPlotter.Engine.Render.ChartThemeKind Look => OnaPlotter.Engine.Render.ChartThemeKind.Dark;

        public List<string> Added { get; } = [];
        public List<string> Removed { get; } = [];
        public List<string[]> OrderPushes { get; } = [];

        /// <summary>Every add and remove call, failed or not, in call
        /// order ("add:id", "remove:id").</summary>
        public List<string> Calls { get; } = [];

        /// <summary>How many of the next adds / removes / order pushes
        /// throw.</summary>
        public int FailAdds { get; set; }
        public int FailRemoves { get; set; }
        public int FailOrderPushes { get; set; }

        /// <summary>Every order push call, failed or not.</summary>
        public int OrderPushAttempts { get; private set; }

        /// <summary>Records the most recent upscaleLevels arg so tests
        /// can assert the controller resolved it correctly from
        /// IMapDisplaySettings.ChartUpscaleEnabled / Levels.</summary>
        public List<int> UpscaleLevelsCalls { get; } = [];

        /// <summary>Records the most recent attribution arg. Built-in
        /// OSM / OpenSeaMap charts ship a non-empty ODbL credit; SK
        /// chart-server entries ship empty.</summary>
        public List<string> AttributionCalls { get; } = [];

        /// <summary>The tile URL of every add, in call order.</summary>
        public List<string> TileUrlCalls { get; } = [];

        /// <summary>Records min / max zoom and bounds. Lets tests pin
        /// the controller's positive-int guard for hostile MaxZoom
        /// values and bounds forwarding.</summary>
        public List<int> MinZoomCalls { get; } = [];
        public List<int> MaxZoomCalls { get; } = [];
        public List<double[]?> BoundsCalls { get; } = [];
        public List<bool> OverlayCalls { get; } = [];
        public List<string?> VectorStyleCalls { get; } = [];

        public void AddChartLayer(ChartSource source)
        {
            string id = source.Id;
            Calls.Add("add:" + id);
            if (FailAdds > 0) { FailAdds--; throw new InvalidOperationException("no source"); }
            Added.Add(id);
            UpscaleLevelsCalls.Add(source.UpscaleLevels);
            AttributionCalls.Add(source.Attribution);
            TileUrlCalls.Add(source.TileUrl);
            MinZoomCalls.Add(source.MinZoom);
            MaxZoomCalls.Add(source.MaxZoom);
            BoundsCalls.Add(source.Bounds);
            OverlayCalls.Add(source.Overlay);
            VectorStyleCalls.Add(source.VectorStyle);
        }

        /// <summary>The chart named to take over, of every remove.</summary>
        public List<string?> CoveredByCalls { get; } = [];

        public void RemoveChartLayer(string id, string? coveredBy = null)
        {
            Calls.Add("remove:" + id);
            CoveredByCalls.Add(coveredBy);
            if (FailRemoves > 0) { FailRemoves--; throw new InvalidOperationException("no frame"); }
            Removed.Add(id);
        }

        public void SetChartLayerOrder(string[] orderedIds)
        {
            OrderPushAttempts++;
            if (FailOrderPushes > 0) { FailOrderPushes--; throw new InvalidOperationException("no order"); }
            OrderPushes.Add(orderedIds);
        }

        public void SetChartFilter(ChartFilter filter) =>
            throw new InvalidOperationException("the display settings push the filter, not ChartLayerController");
        public void SetUnits(UnitSystem units) =>
            throw new InvalidOperationException("the display settings push the units, not ChartLayerController");
    }

    private static SignalkChart Chart(string id, string name = "Chart") => new()
    {
        Identifier = id,
        Name = name,
        TilemapUrl = $"https://tile.example/{id}/{{z}}/{{x}}/{{y}}.png",
        MinZoom = 1,
        MaxZoom = 18,
    };

    /// <summary>Minimal IChartSettings implementation that round-trips
    /// through real persisted state. Lets the controller's reorder /
    /// quick-bar / enabled-set logic drive against a live store, and
    /// counts the writes so tests can pin how often a batch persists.</summary>
    private sealed class ChartFakeSettings : OnaPlotter.Services.Settings.IChartSettings
    {
        private HashSet<string> _enabled = new(StringComparer.Ordinal);
        private HashSet<string> _quickBar = new(StringComparer.Ordinal);
        private List<string> _order = [];

        public ChartFakeSettings(
            IEnumerable<string>? enabled = null,
            IEnumerable<string>? quickBar = null,
            IEnumerable<string>? order = null)
        {
            if (enabled is not null) _enabled = new HashSet<string>(enabled, StringComparer.Ordinal);
            if (quickBar is not null) _quickBar = new HashSet<string>(quickBar, StringComparer.Ordinal);
            if (order is not null) _order = order.ToList();
        }

        public int EnabledWrites { get; private set; }
        public int QuickBarWrites { get; private set; }
        public int OrderWrites { get; private set; }

        public bool ChartsSeeded { get; set; }
        public int MarkSeededCalls { get; private set; }
        public IReadOnlySet<string> EnabledChartIds => _enabled;
        public IReadOnlySet<string> EnabledRouteIds => new HashSet<string>();
        public IReadOnlySet<string> QuickBarChartIds => _quickBar;
        public IReadOnlyList<string> ChartOrder => _order;

        public Task MarkChartsSeededAsync()
        {
            MarkSeededCalls++;
            ChartsSeeded = true;
            return Task.CompletedTask;
        }

        public Task SetEnabledChartsAsync(IEnumerable<string> ids)
        {
            EnabledWrites++;
            _enabled = new HashSet<string>(ids, StringComparer.Ordinal);
            if (NextEnabledWriteGate is not { } gate) return Task.CompletedTask;
            NextEnabledWriteGate = null;
            return gate.Task;
        }

        /// <summary>Holds the next enabled-set write open (the value is
        /// taken at once, as AppSettingsService does, and storage answers
        /// later).</summary>
        public TaskCompletionSource? NextEnabledWriteGate { get; set; }

        public Task SetEnabledRoutesAsync(IEnumerable<string> ids) => Task.CompletedTask;

        public Task SetQuickBarChartsAsync(IEnumerable<string> ids)
        {
            QuickBarWrites++;
            _quickBar = new HashSet<string>(ids, StringComparer.Ordinal);
            return Task.CompletedTask;
        }

        public Task SetChartOrderAsync(IEnumerable<string> ids)
        {
            OrderWrites++;
            _order = ids.ToList();
            return Task.CompletedTask;
        }
    }

    /// <summary>Minimal IMapDisplaySettings stub. The controller only
    /// consults ChartUpscaleEnabled / ChartUpscaleLevels; everything
    /// else returns sensible defaults.</summary>
    private sealed class DisplayFakeSettings : OnaPlotter.Services.Settings.IMapDisplaySettings
    {
        public bool ChartUpscaleEnabled { get; set; }
        public int ChartUpscaleLevels { get; set; } = 2;
        public string MapOrientation => "north";
        public string ShipOrientationSource => "headingTrue";
        public bool FollowBoat => true;
        public int FollowLookAheadPercent => 25;
        public int FollowResumeSeconds => 0;
        public bool LaylinesVisible => false;
        public bool ShipLinesVisible => true;
        public bool LocalTrackVisible => true;
        public bool ServerTrackVisible => true;
        public string ServerTrackDuration => "all";
        public string ServerTrackResolution => "15m";
        public bool ServerTrackWithinBounds => true;
        public bool RadarRangeRingsEnabled => true;
        public int RadarRangeRingsCount => 4;
        public bool DistanceRingsEnabled => false;
        public double DistanceRingsBaseNm => 0.5;
        public int DistanceRingsCount => 4;
        public bool RadarUseWireBearing => false;
        public bool RadarClutterFilter => false;
        public double RadarBearingCorrectionDeg => 0.0;
        public bool TideVisible => true;
        public bool AtonsVisible => true;
        public bool AisLabelsVisible => true;
        public double WeatherOverlayOpacity => 0.5;
        public int ChartContrastPercent => 100;
        public int ChartSaturationPercent => 100;
        public int ChartBrightnessPercent => 100;
        public bool HarborMode => false;
        public bool BigType => false;
        public CoordinateFormat PositionFormat { get; set; }
        public UnitChoice Units { get; set; }
        public bool ExpandAllHud => false;
        public bool ShowAutopilotHud => false;
        public bool ShowRadarHud => false;
        public bool ShowWeatherHud => true;
        public bool RouteForecastLabels => true;
        public bool WindForecastVisible => false;
        public bool TidalCurrentVisible => false;
        public bool ShowDefaultHud => true;
        public double OwnCogVectorMinutes => 10.0;
        public double AisCogVectorMinutes => 10.0;
        public double AisInactiveMinutes => 5.0;
        public double AisRemoveMinutes => 10.0;
        public Task SetMapOrientationAsync(string v) => Task.CompletedTask;
        public Task SetShipOrientationSourceAsync(string v) => Task.CompletedTask;
        public Task SetFollowBoatAsync(bool v) => Task.CompletedTask;
        public Task SetFollowLookAheadPercentAsync(int v) => Task.CompletedTask;
        public Task SetFollowResumeSecondsAsync(int v) => Task.CompletedTask;
        public Task SetLaylinesVisibleAsync(bool v) => Task.CompletedTask;
        public Task SetShipLinesVisibleAsync(bool v) => Task.CompletedTask;
        public Task SetLocalTrackVisibleAsync(bool v) => Task.CompletedTask;
        public Task SetServerTrackVisibleAsync(bool v) => Task.CompletedTask;
        public Task SetServerTrackDurationAsync(string v) => Task.CompletedTask;
        public Task SetServerTrackResolutionAsync(string v) => Task.CompletedTask;
        public Task SetServerTrackWithinBoundsAsync(bool v) => Task.CompletedTask;
        public Task SetRadarRangeRingsEnabledAsync(bool v) => Task.CompletedTask;
        public Task SetRadarRangeRingsCountAsync(int v) => Task.CompletedTask;
        public Task SetDistanceRingsEnabledAsync(bool v) => Task.CompletedTask;
        public Task SetDistanceRingsBaseNmAsync(double v) => Task.CompletedTask;
        public Task SetDistanceRingsCountAsync(int v) => Task.CompletedTask;
        public Task SetRadarUseWireBearingAsync(bool v) => Task.CompletedTask;
        public Task SetRadarClutterFilterAsync(bool v) => Task.CompletedTask;
        public Task SetRadarBearingCorrectionDegAsync(double v) => Task.CompletedTask;
        public Task SetTideVisibleAsync(bool v) => Task.CompletedTask;
        public Task SetAtonsVisibleAsync(bool v) => Task.CompletedTask;
        public Task SetAisLabelsVisibleAsync(bool v) => Task.CompletedTask;
        public Task SetWeatherOverlayOpacityAsync(double v) => Task.CompletedTask;
        public Task SetChartContrastPercentAsync(int v) => Task.CompletedTask;
        public Task SetChartSaturationPercentAsync(int v) => Task.CompletedTask;
        public Task SetChartBrightnessPercentAsync(int v) => Task.CompletedTask;
        public Task SetChartUpscaleEnabledAsync(bool v) { ChartUpscaleEnabled = v; return Task.CompletedTask; }
        public Task SetChartUpscaleLevelsAsync(int v) { ChartUpscaleLevels = v; return Task.CompletedTask; }
        public Task SetHarborModeAsync(bool v) => Task.CompletedTask;
        public Task SetBigTypeAsync(bool v) => Task.CompletedTask;
        public ChartThemeChoice ChartTheme => ChartThemeChoice.SameAsApp;
        public Task SetChartThemeAsync(ChartThemeChoice v) => Task.CompletedTask;
        public Task SetPositionFormatAsync(CoordinateFormat value) => Task.CompletedTask;
        public Task SetUnitsAsync(UnitChoice value) => Task.CompletedTask;
        public Task SetExpandAllHudAsync(bool v) => Task.CompletedTask;
        public Task SetShowAutopilotHudAsync(bool v) => Task.CompletedTask;
        public Task SetShowRadarHudAsync(bool v) => Task.CompletedTask;
        public Task SetShowWeatherHudAsync(bool v) => Task.CompletedTask;
        public Task SetRouteForecastLabelsAsync(bool v) => Task.CompletedTask;
        public Task SetWindForecastVisibleAsync(bool v) => Task.CompletedTask;
        public Task SetTidalCurrentVisibleAsync(bool v) => Task.CompletedTask;
        public Task SetShowDefaultHudAsync(bool v) => Task.CompletedTask;
        public Task SetOwnCogVectorMinutesAsync(double v) => Task.CompletedTask;
        public Task SetAisCogVectorMinutesAsync(double v) => Task.CompletedTask;
        public Task SetAisInactiveMinutesAsync(double v) => Task.CompletedTask;
        public Task SetAisRemoveMinutesAsync(double v) => Task.CompletedTask;
    }

    /// <summary>Info toasts and log entries of the controller under test.</summary>
    private readonly List<(string name, string msg)> _infos = [];
    private readonly RecordingLogger<ChartLayerController> _log = new();
    /// <summary>Whether the vector base map is wanted, as last told.</summary>
    private bool? _vectorBaseWanted;

    private const string AddFailed = "could not enable (no source); tap the chip to try again";

    private (ChartLayerController ctrl, FakeCharts layers, ChartFakeSettings settings, DisplayFakeSettings display, List<(string name, string msg)> errors)
        New(ChartFakeSettings? saved = null)
    {
        var layers = new FakeCharts();
        var settings = saved ?? new ChartFakeSettings();
        var display = new DisplayFakeSettings();
        var errors = new List<(string, string)>();
        var ctrl = new ChartLayerController(
            new FakeMapLayers(MapLayers.Silent with { Charts = layers }), settings, display, _log,
            (name, msg) => errors.Add((name, msg)), (name, msg) => _infos.Add((name, msg)),
            wanted => _vectorBaseWanted = wanted);
        return (ctrl, layers, settings, display, errors);
    }

    [Test]
    public async Task Toggle_On_Adds_Layer_And_Persists_Enabled()
    {
        var (ctrl, layers, settings, _, _) = New();

        await ctrl.ToggleAsync(Chart("c1"), true);

        await Assert.That(layers.Added).IsEquivalentTo(["c1"]);
        await Assert.That(ctrl.EnabledCharts.Contains("c1")).IsTrue();
        await Assert.That(settings.EnabledChartIds.Contains("c1")).IsTrue();
    }

    [Test]
    public async Task Toggle_On_Adds_To_Quick_Bar_And_Order()
    {
        // Auto-enable side-effects: the chart must end up in both the
        // quick-bar set and the persisted draw order list. Without the
        // first the helm has no chip to hide it again; without the
        // second the up/down reorder buttons are dead.
        var (ctrl, layers, settings, _, _) = New();

        await ctrl.ToggleAsync(Chart("c1"), true);

        await Assert.That(ctrl.QuickBarCharts.Contains("c1")).IsTrue();
        await Assert.That(settings.ChartOrder).Contains("c1");
    }

    [Test]
    public async Task Toggle_Off_Removes_Layer_And_Persists()
    {
        var (ctrl, layers, settings, _, _) = New();
        await ctrl.ToggleAsync(Chart("c1"), true);

        await ctrl.ToggleAsync(Chart("c1"), false);

        await Assert.That(layers.Removed).IsEquivalentTo(["c1"]);
        await Assert.That(ctrl.EnabledCharts.Contains("c1")).IsFalse();
        await Assert.That(settings.EnabledChartIds.Contains("c1")).IsFalse();
    }

    [Test]
    public async Task Toggle_On_PassesOverlayFlagFromChart()
    {
        // OpenSeaMap must be drawn as an overlay (above weather radar);
        // a plain SK chart stays a base chart.
        var (ctrl, layers, _, _, _) = New();

        await ctrl.ToggleAsync(BuiltInCharts.All.First(c => c.Identifier == BuiltInCharts.OpenSeaMapIdentifier), true);
        await ctrl.ToggleAsync(Chart("c1"), true);

        await Assert.That(layers.OverlayCalls).IsEquivalentTo([true, false]);
    }

    [Test]
    public async Task Toggle_On_TrustedAttribution_PassesThroughRaw()
    {
        // Built-in OSM / OpenSeaMap entries ship IsTrustedAttribution
        // = true so their hardcoded ODbL credits keep their clickable
        // links. The sanitizer must not strip them.
        var (ctrl, layers, _, _, _) = New();
        var chart = Chart("c1");
        chart.Attribution = "<a href=\"https://x\">© X</a>";
        chart.IsTrustedAttribution = true;

        await ctrl.ToggleAsync(chart, true);

        await Assert.That(layers.AttributionCalls[0]).IsEqualTo(chart.Attribution);
    }

    [Test]
    public async Task Toggle_On_UntrustedAttribution_HtmlEscaped()
    {
        // SK chart-server entries default IsTrustedAttribution = false
        // because the credit line renders markup; a hostile provider's
        // "<img onerror=...>" would otherwise execute in the WASM origin. Pin
        // the escape so the tag renders as visible text.
        var (ctrl, layers, _, _, _) = New();
        var chart = Chart("c1");
        chart.Attribution = "<img src=x onerror=alert(1)>";
        chart.IsTrustedAttribution = false;

        await ctrl.ToggleAsync(chart, true);

        await Assert.That(layers.AttributionCalls[0]).DoesNotContain("<img");
        await Assert.That(layers.AttributionCalls[0]).Contains("&lt;img");
    }

    [Test]
    [Arguments(null, null, 1, 18)]
    [Arguments(0, 0, 1, 18)]
    [Arguments(-5, -1, 1, 18)] // a negative minimum is no zoom
    [Arguments(2, 15, 2, 15)]
    [Arguments(2, 22, 2, 22)] // the map caps it anyway
    public async Task Toggle_On_ZoomsThatAreNone_GetTheDefaults(int? min, int? max, int expectedMin, int expectedMax)
    {
        var (ctrl, layers, _, _, _) = New();
        var chart = Chart("c1");
        chart.MinZoom = min;
        chart.MaxZoom = max;

        await ctrl.ToggleAsync(chart, true);

        await Assert.That(layers.MinZoomCalls[0]).IsEqualTo(expectedMin);
        await Assert.That(layers.MaxZoomCalls[0]).IsEqualTo(expectedMax);
    }

    [Test]
    [Arguments(false, 0, true, 0)]    // master off -> 0
    [Arguments(false, 5, true, 0)]    // master off, levels irrelevant
    [Arguments(false, 5, false, 0)]   // both off
    [Arguments(true, 0, true, 0)]     // master on, levels=0 -> 0 (A/B path)
    [Arguments(true, 2, true, 2)]     // happy path
    [Arguments(true, 5, true, 5)]     // max levels
    [Arguments(true, 5, false, 0)]    // chart opt-out forces 0 even when master on
    [Arguments(true, 99, true, 5)]    // out-of-range clamps via Effective
    [Arguments(true, -5, true, 0)]    // out-of-range below floor clamps via Effective
    public async Task Toggle_On_UpscaleResolution_CrossProduct(
        bool masterEnabled, int configuredLevels, bool chartAllowUpscale, int expectedJsValue)
    {
        // The 6-cell truth table: (master flag, levels, chart opt-out)
        // -> what lands in the upscaleLevels argument. Two cells were
        // pinned by previous tests; this matrix locks down all six
        // plus the out-of-range edges so a regression in either
        // ChartUpscale.Effective or the controller's AllowUpscale
        // gating is one assertion away from a red.
        var (ctrl, layers, _, display, _) = New();
        display.ChartUpscaleEnabled = masterEnabled;
        display.ChartUpscaleLevels = configuredLevels;
        var chart = Chart("c1");
        chart.AllowUpscale = chartAllowUpscale;

        await ctrl.ToggleAsync(chart, true);

        await Assert.That(layers.UpscaleLevelsCalls.Count).IsEqualTo(1);
        await Assert.That(layers.UpscaleLevelsCalls[0]).IsEqualTo(expectedJsValue);
    }

    [Test]
    public async Task A_Layer_That_Fails_Is_Told_Once_And_Drawn_By_The_Next_Tap()
    {
        // The engine throws on the add. The helm's choice is saved, the
        // toast says what failed and what to do, the log has it,
        // and a tap on the chip (which shows the chart off) draws it.
        var (ctrl, layers, settings, _, errors) = New();
        layers.FailAdds = 1;

        await ctrl.ToggleAsync(Chart("c1", "OpenSeaMap"), true);

        await Assert.That(errors).IsEquivalentTo([("OpenSeaMap", AddFailed)]);
        await Assert.That(_log.Entries.Select(e => e.Message)).IsEquivalentTo(["Chart c1: could not enable its layer"]);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["c1"]);
        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(["c1"]);
        await Assert.That(layers.OrderPushAttempts).IsEqualTo(0);

        await ctrl.ToggleAsync(Chart("c1", "OpenSeaMap"), true);

        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["c1"]);
        await Assert.That(errors.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Quick_Bar_Untick_Tears_Down_Active_Chart()
    {
        // Helm un-ticks the chart in Layers panel -> rendering ALSO
        // goes off (so a removed chart doesn't ghost on the map).
        var (ctrl, layers, _, _, _) = New();
        await ctrl.ToggleAsync(Chart("c1"), true);

        await ctrl.ToggleQuickBarAsync(Chart("c1"), false);

        await Assert.That(layers.Removed).IsEquivalentTo(["c1"]);
        await Assert.That(ctrl.QuickBarCharts.Contains("c1")).IsFalse();
        await Assert.That(ctrl.EnabledCharts.Contains("c1")).IsFalse();
    }

    [Test]
    public async Task Quick_Bar_Tick_Activates_Inactive_Chart()
    {
        // Inverse: ticking the row in the panel = "I want this
        // chart". Activates rendering so the user doesn't have to
        // tap a separate quick-bar chip after.
        var (ctrl, layers, _, _, _) = New();

        await ctrl.ToggleQuickBarAsync(Chart("c1"), true);

        await Assert.That(layers.Added).IsEquivalentTo(["c1"]);
        await Assert.That(ctrl.QuickBarCharts.Contains("c1")).IsTrue();
    }

    [Test]
    public async Task Reorder_Up_Swaps_With_Previous()
    {
        // Three charts in order [a, b, c]; reorder b up (-1) yields
        // [b, a, c]. Pushed to the chart so the z-stack matches.
        var (ctrl, layers, settings, _, _) = New();
        await ctrl.ToggleAsync(Chart("a"), true);
        await ctrl.ToggleAsync(Chart("b"), true);
        await ctrl.ToggleAsync(Chart("c"), true);

        await ctrl.ReorderAsync(Chart("b"), -1);

        await Assert.That(settings.ChartOrder).IsEquivalentTo(["b", "a", "c"]);
        await Assert.That(layers.OrderPushes[^1]).IsEquivalentTo(
            new[] { "b", "a", "c" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Reorder_Down_Swaps_With_Next()
    {
        var (ctrl, layers, settings, _, _) = New();
        await ctrl.ToggleAsync(Chart("a"), true);
        await ctrl.ToggleAsync(Chart("b"), true);
        await ctrl.ToggleAsync(Chart("c"), true);

        await ctrl.ReorderAsync(Chart("a"), +1);

        await Assert.That(settings.ChartOrder).IsEquivalentTo(["b", "a", "c"]);
    }

    [Test]
    public async Task Reorder_At_Top_Edge_Is_No_Op()
    {
        var (ctrl, layers, settings, _, _) = New();
        await ctrl.ToggleAsync(Chart("a"), true);
        await ctrl.ToggleAsync(Chart("b"), true);

        int pushesBefore = layers.OrderPushes.Count;
        await ctrl.ReorderAsync(Chart("a"), -1);

        await Assert.That(layers.OrderPushes.Count).IsEqualTo(pushesBefore);
        await Assert.That(settings.ChartOrder).IsEquivalentTo(["a", "b"]);
    }

    [Test]
    public async Task Reorder_Pads_Order_With_Missing_Enabled_Charts()
    {
        // Defensive: a stale ChartOrder list missing some currently-
        // enabled ids must NOT silently break the reorder. The
        // controller pads the list before the swap.
        var (ctrl, layers, settings, _, _) = New();
        await ctrl.ToggleAsync(Chart("a"), true);
        await ctrl.ToggleAsync(Chart("b"), true);
        // Simulate a stale state: persisted order has only "a".
        await settings.SetChartOrderAsync(new[] { "a" });

        await ctrl.ReorderAsync(Chart("b"), -1);

        await Assert.That(settings.ChartOrder).Contains("b");
        await Assert.That(settings.ChartOrder.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Apply_Order_Sorts_Charts_By_Persisted_Index()
    {
        var (ctrl, _, settings, _, _) = New();
        await settings.SetChartOrderAsync(new[] { "c", "a", "b" });
        var charts = new[] { Chart("a", "Alpha"), Chart("b", "Bravo"), Chart("c", "Charlie") };

        var sorted = ctrl.ApplyOrder(charts);

        await Assert.That(sorted.Select(c => c.Identifier).ToList())
            .IsEquivalentTo(new[] { "c", "a", "b" });
    }

    [Test]
    public async Task Apply_Order_Appends_Unseen_Charts()
    {
        // A chart that's not in the persisted order falls to the end
        // (preserves server-provided order among the unseen).
        var (ctrl, _, settings, _, _) = New();
        await settings.SetChartOrderAsync(new[] { "a" });
        var charts = new[] { Chart("a"), Chart("b"), Chart("c") };

        var sorted = ctrl.ApplyOrder(charts);

        await Assert.That(sorted.Select(c => c.Identifier).ToList())
            .IsEquivalentTo(new[] { "a", "b", "c" });
    }

    [Test]
    public async Task Reorder_Fires_OnChartOrderChanged()
    {
        // The page wires this hook to re-sort availableCharts; the
        // reorder button looks dead without it.
        var (ctrl, _, _, _, _) = New();
        await ctrl.ToggleAsync(Chart("a"), true);
        await ctrl.ToggleAsync(Chart("b"), true);
        bool fired = false;
        ctrl.OnChartOrderChanged = () => fired = true;

        await ctrl.ReorderAsync(Chart("b"), -1);

        await Assert.That(fired).IsTrue();
    }

    // --- Restore: the saved enabled set is the helm's choice ---

    private static readonly string[] BuiltInIds = [BuiltInCharts.OsmIdentifier, BuiltInCharts.OpenSeaMapIdentifier];

    private static SignalkChart OpenSeaMap() =>
        BuiltInCharts.All.Single(c => c.Identifier == BuiltInCharts.OpenSeaMapIdentifier);

    /// <summary>What ChartApi answers with the Signal K server offline.</summary>
    private static List<SignalkChart> OfflineList() => [.. BuiltInCharts.All];

    /// <summary>What ChartApi answers with the server up: the built-ins,
    /// then the server's charts.</summary>
    private static List<SignalkChart> OnlineList(params string[] serverIds) =>
        [.. BuiltInCharts.All, .. serverIds.Select(id => Chart(id, id))];

    [Test]
    public async Task Restore_With_Server_Offline_Keeps_Every_Saved_Chart()
    {
        // The iPad boots before the Pi: only the built-ins are listed.
        // OSM is drawn, the two Signal K charts stay saved for later.
        var saved = new ChartFakeSettings(enabled: ["osm", "sk-bahamas", "sk-exumas"]);
        var (ctrl, layers, settings, _, _) = New(saved);

        await ctrl.RestoreAsync(OfflineList());

        await Assert.That(layers.Added).IsEquivalentTo(["osm"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm", "sk-bahamas", "sk-exumas"]);
    }

    [Test]
    public async Task Next_Boot_With_Server_Up_Restores_Charts_Saved_Before_An_Offline_Boot()
    {
        // Boot 1 with the server offline, then the helm turns
        // OpenSeaMap on (a later write of the enabled set). Boot 2 with
        // the server up must draw every chart from before boot 1.
        var saved = new ChartFakeSettings(enabled: ["osm", "sk-bahamas"]);
        var (offline, _, _, _, _) = New(saved);
        await offline.RestoreAsync(OfflineList());
        await offline.ToggleAsync(OpenSeaMap(), true);

        var (online, layers, settings, _, _) = New(saved);
        await online.RestoreAsync(OnlineList("sk-bahamas"));

        await Assert.That(online.EnabledCharts).IsEquivalentTo(["osm", "openseamap", "sk-bahamas"]);
        await Assert.That(layers.Added).IsEquivalentTo(["osm", "openseamap", "sk-bahamas"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm", "openseamap", "sk-bahamas"]);
    }

    [Test]
    public async Task Restore_With_The_Server_Back_Draws_The_Charts_It_Now_Lists()
    {
        // Same page, the server comes up: the page re-fetches the list
        // and restores again. Only the charts not drawn yet are added.
        var saved = new ChartFakeSettings(enabled: ["osm", "sk-bahamas", "sk-exumas"]);
        var (ctrl, layers, settings, _, _) = New(saved);
        await ctrl.RestoreAsync(OfflineList());

        await ctrl.RestoreAsync(OnlineList("sk-bahamas", "sk-exumas", "sk-unused"));

        await Assert.That(layers.Added).IsEquivalentTo(["osm", "sk-bahamas", "sk-exumas"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm", "sk-bahamas", "sk-exumas"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm", "sk-bahamas", "sk-exumas"]);
    }

    [Test]
    public async Task Restore_Of_Many_Charts_Writes_Each_Setting_At_Most_Once()
    {
        // A saved set that the order and quick bar don't know yet (both
        // empty): restore draws all five, then writes the order and the
        // quick bar once each. Restoring doesn't change the helm's
        // choice, so the enabled set isn't written at all.
        string[] ids = ["c1", "c2", "c3", "c4", "c5"];
        var saved = new ChartFakeSettings(enabled: ids);
        var (ctrl, layers, settings, _, _) = New(saved);
        int orderChanged = 0;
        ctrl.OnChartOrderChanged = () => orderChanged++;

        await ctrl.RestoreAsync(ids.Select(id => Chart(id)).ToList());

        await Assert.That(layers.Added).IsEquivalentTo(ids, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(settings.EnabledWrites).IsEqualTo(0);
        await Assert.That(settings.OrderWrites).IsEqualTo(1);
        await Assert.That(settings.QuickBarWrites).IsEqualTo(1);
        await Assert.That(orderChanged).IsEqualTo(1);
        await Assert.That(settings.ChartOrder).IsEquivalentTo(ids, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(ids);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(ids);
    }

    [Test]
    public async Task Restore_Of_Charts_Already_In_Order_And_Quick_Bar_Writes_Nothing()
    {
        // The everyday reload: every drawn chart is already ordered and
        // in the quick bar, so the restore persists nothing.
        string[] ids = ["osm", "sk-bahamas", "sk-exumas"];
        var saved = new ChartFakeSettings(enabled: ids, quickBar: ids, order: ids);
        var (ctrl, _, settings, _, _) = New(saved);

        await ctrl.RestoreAsync(OnlineList("sk-bahamas", "sk-exumas"));

        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(ids);
        await Assert.That(settings.EnabledWrites).IsEqualTo(0);
        await Assert.That(settings.OrderWrites).IsEqualTo(0);
        await Assert.That(settings.QuickBarWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Restore_Appends_Only_Unordered_Charts_After_The_Saved_Order()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b", "sk-c"], order: ["sk-b", "sk-unlisted"]);
        var (ctrl, _, settings, _, _) = New(saved);

        await ctrl.RestoreAsync([Chart("sk-a"), Chart("sk-b"), Chart("sk-c")]);

        await Assert.That(settings.ChartOrder).IsEquivalentTo(
            ["sk-b", "sk-unlisted", "sk-a", "sk-c"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Quick_Bar_Survives_A_Reload_Including_Members_That_Were_Not_Enabled()
    {
        // The helm keeps three charts in the quick bar but only shows
        // OSM. Reloading must keep all three chips, in memory and saved.
        var saved = new ChartFakeSettings(
            enabled: ["osm"],
            quickBar: ["osm", "sk-bahamas", "sk-exumas"],
            order: ["osm"]);
        var (ctrl, _, settings, _, _) = New(saved);

        await ctrl.RestoreAsync(OnlineList("sk-bahamas", "sk-exumas"));

        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(["osm", "sk-bahamas", "sk-exumas"]);
        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(["osm", "sk-bahamas", "sk-exumas"]);
    }

    [Test]
    public async Task Quick_Bar_Keeps_Unlisted_Members_Through_An_Offline_Restore()
    {
        // Offline boot: OSM is restored and isn't in the quick bar yet,
        // so the restore adds it and writes the quick bar. That write
        // must still carry the Signal K member the list lacks.
        var saved = new ChartFakeSettings(enabled: ["osm"], quickBar: ["sk-bahamas"]);
        var (ctrl, _, settings, _, _) = New(saved);

        await ctrl.RestoreAsync(OfflineList());

        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(["osm", "sk-bahamas"]);
    }

    [Test]
    public async Task Restore_Keeps_The_Chip_Of_A_Listed_Chart_The_Helm_Hid()
    {
        // "Hidden, tap to show": the server lists the chart and it sits in
        // the quick bar, but it isn't enabled. Restoring the enabled charts
        // draws only those, and the quick bar the restore writes (OSM is
        // new to it) keeps the hidden chart's chip.
        var saved = new ChartFakeSettings(enabled: ["osm"], quickBar: ["sk-bahamas"]);
        var (ctrl, layers, settings, _, _) = New(saved);

        await ctrl.RestoreAsync([Chart("osm"), Chart("sk-bahamas")]);

        await Assert.That(layers.Added).DoesNotContain("sk-bahamas");
        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(["osm", "sk-bahamas"]);
        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(["osm", "sk-bahamas"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm"]);
    }

    [Test]
    public async Task Toggle_Before_The_First_Restore_Keeps_The_Saved_Quick_Bar()
    {
        // Every quick-bar write starts from the saved members, whichever
        // call comes first.
        var saved = new ChartFakeSettings(quickBar: ["sk-bahamas"]);
        var (ctrl, _, settings, _, _) = New(saved);

        await ctrl.ToggleAsync(Chart("sk-exumas"), true);

        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(["sk-bahamas", "sk-exumas"]);
        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(["sk-bahamas", "sk-exumas"]);
    }

    [Test]
    public async Task Quick_Bar_Untick_Before_The_First_Restore_Keeps_The_Other_Members()
    {
        var saved = new ChartFakeSettings(quickBar: ["sk-bahamas", "sk-exumas"]);
        var (ctrl, _, settings, _, _) = New(saved);

        await ctrl.ToggleQuickBarAsync(Chart("sk-bahamas"), false);

        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(["sk-exumas"]);
    }

    [Test]
    public async Task Disable_Removes_A_Saved_Chart_The_Server_Does_Not_List()
    {
        // Only the helm's explicit off removes a saved id. After it, a
        // restore with the server back no longer draws that chart.
        var saved = new ChartFakeSettings(enabled: ["osm", "sk-bahamas", "sk-exumas"]);
        var (ctrl, layers, settings, _, _) = New(saved);
        await ctrl.RestoreAsync(OfflineList());

        await ctrl.ToggleAsync(Chart("sk-bahamas"), false);
        await ctrl.RestoreAsync(OnlineList("sk-bahamas", "sk-exumas"));

        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm", "sk-exumas"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm", "sk-exumas"]);
        await Assert.That(layers.Added).DoesNotContain("sk-bahamas");
    }

    [Test]
    public async Task Restore_Goes_On_Past_A_Failed_Layer_And_Tries_It_Again_Only_Once_The_List_Changes_It()
    {
        // One chart's failure keeps neither the other chart from the map
        // nor its own saved choice. The list is read again every few
        // seconds: the same one changes nothing and says nothing, a new
        // tile URL is worth another try.
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b"]);
        var (ctrl, layers, settings, _, errors) = New(saved);
        layers.FailAdds = 1;

        await ctrl.RestoreAsync([Chart("sk-a", "Alpha"), Chart("sk-b", "Bravo")]);
        await ctrl.RestoreAsync([Chart("sk-a", "Alpha"), Chart("sk-b", "Bravo")]);

        await Assert.That(errors).IsEquivalentTo([("Alpha", AddFailed)]);
        await Assert.That(layers.Calls).IsEquivalentTo(["add:sk-a", "add:sk-b"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-b"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["sk-a", "sk-b"]);

        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v2/{z}/{x}/{y}"), Chart("sk-b", "Bravo")]);

        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a", "sk-b"]);
        await Assert.That(errors.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Failed_Layer_Is_Tried_Again_Once_Its_Chart_Is_Back_In_The_List()
    {
        var (ctrl, layers, _, _, errors) = New(new ChartFakeSettings(enabled: ["sk-a"]));
        layers.FailAdds = 1;
        await ctrl.RestoreAsync([Chart("sk-a")]);

        await ctrl.RestoreAsync([]);
        await ctrl.RestoreAsync([Chart("sk-a")]);

        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(errors.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Quick_Bar_Untick_Removes_A_Saved_Chart_Whose_Layer_Failed()
    {
        // The chart's layer failed on restore. Unticking it in the Layers
        // panel is an explicit off: the next list doesn't bring it back.
        var saved = new ChartFakeSettings(enabled: ["sk-a"], quickBar: ["sk-a"]);
        var (ctrl, layers, settings, _, _) = New(saved);
        layers.FailAdds = 1;
        await ctrl.RestoreAsync([Chart("sk-a")]);

        await ctrl.ToggleQuickBarAsync(Chart("sk-a"), false);
        await ctrl.RestoreAsync([Chart("sk-a")]);

        await Assert.That(layers.Calls).IsEquivalentTo(["add:sk-a"]);
        await Assert.That(settings.EnabledChartIds).IsEmpty();
        await Assert.That(settings.QuickBarChartIds).IsEmpty();
    }

    [Test]
    public async Task A_Restore_During_A_Taps_Save_Draws_And_Saves_The_Chart_Once()
    {
        // The helm switches a new chart on just as the server comes back:
        // the list arrives while storage still holds the tap's save.
        var (ctrl, layers, settings, _, _) = New();
        var write = new TaskCompletionSource();
        settings.NextEnabledWriteGate = write;

        var tap = ctrl.ToggleAsync(Chart("sk-a"), true);
        await ctrl.RestoreAsync([Chart("sk-a")]);
        write.SetResult();
        await tap;

        await Assert.That(layers.Added).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["sk-a"]);
        await Assert.That(settings.ChartOrder).IsEquivalentTo(["sk-a"]);
        await Assert.That(settings.EnabledWrites).IsEqualTo(1);
        await Assert.That(settings.OrderWrites).IsEqualTo(1);
        await Assert.That(settings.QuickBarWrites).IsEqualTo(1);
    }

    [Test]
    public async Task Two_Phase_Restore_Reapplies_The_Saved_Draw_Order()
    {
        // Offline boot draws OSM; the server's chart, drawn later, lands
        // on top. The helm's order keeps it under OSM, so the
        // restore pushes that order.
        var saved = new ChartFakeSettings(
            enabled: ["osm", "sk-bahamas"], order: ["sk-bahamas", "osm"]);
        var (ctrl, layers, _, _, _) = New(saved);

        await ctrl.RestoreAsync(OfflineList());
        await ctrl.RestoreAsync(OnlineList("sk-bahamas"));

        await Assert.That(layers.OrderPushes.Count).IsEqualTo(2);
        await Assert.That(layers.OrderPushes[^1]).IsEquivalentTo(
            ["sk-bahamas", "osm"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Restore_That_Draws_Nothing_Pushes_No_Order()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-bahamas"], order: ["sk-bahamas"]);
        var (ctrl, layers, _, _, _) = New(saved);

        await ctrl.RestoreAsync(OfflineList());

        await Assert.That(layers.OrderPushes).IsEmpty();
    }

    /// <summary>Saved order a, b, c with a and c drawn: b sits in the
    /// middle of the stack the helm set up.</summary>
    private async Task<(ChartLayerController ctrl, FakeCharts layers)> MidOrderRig()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-c"], order: ["sk-a", "sk-b", "sk-c"]);
        var (ctrl, layers, _, _, _) = New(saved);
        await ctrl.RestoreAsync([Chart("sk-a"), Chart("sk-b"), Chart("sk-c")]);
        layers.OrderPushes.Clear();
        return (ctrl, layers);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Turning_On_A_Mid_Order_Chart_Pushes_The_Saved_Order(bool quickBar)
    {
        // The chart stacks the new layer on top; the push puts b back under c.
        var (ctrl, layers) = await MidOrderRig();

        if (quickBar) await ctrl.ToggleQuickBarAsync(Chart("sk-b"), true);
        else await ctrl.ToggleAsync(Chart("sk-b"), true);

        await Assert.That(layers.OrderPushes.Count).IsEqualTo(1);
        await Assert.That(layers.OrderPushes[0]).IsEquivalentTo(
            ["sk-a", "sk-b", "sk-c"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Enable_Batch_Pushes_The_Saved_Order_Once()
    {
        // First-run seeding: one push for the whole batch.
        var (ctrl, layers, _, _, _) = New();

        await ctrl.EnableAsync(OfflineList());

        await Assert.That(layers.OrderPushes.Count).IsEqualTo(1);
        await Assert.That(layers.OrderPushes[0]).IsEquivalentTo(
            BuiltInIds, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Enable_That_Draws_Nothing_Pushes_No_Order()
    {
        // A chart without tiles can't be drawn, one whose layer fails isn't
        // drawn, and an off of a chart that isn't drawn changes no layer:
        // none of them pushes the order.
        var (ctrl, layers) = await MidOrderRig();
        var noTiles = Chart("sk-d");
        noTiles.TilemapUrl = null;
        layers.FailAdds = int.MaxValue;

        await ctrl.EnableAsync([noTiles]);
        await ctrl.ToggleAsync(Chart("sk-b"), true);
        await ctrl.ToggleAsync(Chart("sk-e"), false);

        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a", "sk-c"]);
        await Assert.That(layers.OrderPushes).IsEmpty();
    }

    [Test]
    public async Task An_Order_Slot_Saved_After_The_Add_Is_Still_Pushed()
    {
        // Storage answers slowly: the new chart's layer is in before its
        // order slot is saved. Once it is, the order goes to the chart.
        var saved = new ChartFakeSettings(enabled: ["sk-b", "sk-c"], quickBar: ["sk-b", "sk-c"], order: ["sk-b", "sk-c"]);
        var (ctrl, layers, settings, _, _) = New(saved);
        await ctrl.RestoreAsync([Chart("sk-b"), Chart("sk-c"), Chart("sk-d")]);
        layers.OrderPushes.Clear();
        var write = new TaskCompletionSource();
        settings.NextEnabledWriteGate = write;

        var tap = ctrl.ToggleAsync(Chart("sk-d"), true);
        await Assert.That(layers.Added).Contains("sk-d");
        write.SetResult();
        await tap;

        await Assert.That(layers.OrderPushes[^1]).IsEquivalentTo(
            ["sk-b", "sk-c", "sk-d"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Failed_Order_Push_Is_Told_Once_And_Sent_Again_With_The_Next_Order()
    {
        // The charts are drawn all the same. The same list and order again
        // push nothing; a reorder does, and a later failure is told anew.
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b"], order: ["sk-a", "sk-b"]);
        var (ctrl, layers, _, _, errors) = New(saved);
        layers.FailOrderPushes = 1;

        await ctrl.RestoreAsync([Chart("sk-a"), Chart("sk-b")]);
        await ctrl.RestoreAsync([Chart("sk-a"), Chart("sk-b")]);

        await Assert.That(errors).IsEquivalentTo([("stack", "could not apply the draw order (no order)")]);
        await Assert.That(_log.Entries.Select(e => e.Message)).IsEquivalentTo(["Could not apply the draw order of the charts"]);
        await Assert.That(layers.OrderPushAttempts).IsEqualTo(1);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a", "sk-b"]);

        await ctrl.ReorderAsync(Chart("sk-b"), -1);
        await Assert.That(layers.OrderPushes.Single()).IsEquivalentTo(
            ["sk-b", "sk-a"], TUnit.Assertions.Enums.CollectionOrdering.Matching);

        layers.FailOrderPushes = 1;
        await ctrl.ReorderAsync(Chart("sk-b"), +1);
        await Assert.That(errors.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_New_Layer_Sends_A_Failed_Order_Again()
    {
        // sk-c already has its slot, so the saved order stays the same.
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b"], order: ["sk-b", "sk-c", "sk-a"]);
        var (ctrl, layers, _, _, _) = New(saved);
        layers.FailOrderPushes = 1;
        await ctrl.RestoreAsync([Chart("sk-a"), Chart("sk-b"), Chart("sk-c")]);

        await ctrl.EnableAsync([Chart("sk-c")]);

        await Assert.That(layers.OrderPushes.Single()).IsEquivalentTo(
            ["sk-b", "sk-c", "sk-a"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Rebuild_Whose_Add_Fails_Shows_The_Chart_Off()
    {
        // The old layer is gone by then: the chip must say so, and the tap
        // the toast asks for draws the new one.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, layers, _, _, errors) = New(saved);
        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v1/{z}/{x}/{y}")]);
        layers.FailAdds = 1;

        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v2/{z}/{x}/{y}")]);

        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(errors).IsEquivalentTo([("sk-a", AddFailed)]);

        await ctrl.ToggleAsync(ChartAt("sk-a", "http://pi/v2/{z}/{x}/{y}"), true);
        await Assert.That(layers.TileUrlCalls[^1]).IsEqualTo("http://pi/v2/{z}/{x}/{y}");
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
    }

    [Test]
    public async Task Quick_Bar_Is_Loaded_On_Construction()
    {
        var saved = new ChartFakeSettings(quickBar: ["sk-bahamas", "osm"]);
        var (ctrl, _, _, _, _) = New(saved);

        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(["sk-bahamas", "osm"]);
    }

    [Test]
    public async Task Nothing_Is_Written_Or_Pushed_Once_The_Page_Is_Gone()
    {
        // The helm leaves the chart while a tap is being saved: the closed
        // chart takes calls silently by then. The tap goes no further, and
        // calls made afterwards change and write nothing.
        var (ctrl, layers, settings, _, _) = New();
        var write = new TaskCompletionSource();
        settings.NextEnabledWriteGate = write;

        var tap = ctrl.ToggleAsync(Chart("sk-a"), true);
        ctrl.MarkDisposed();
        write.SetResult();
        await tap;
        await ctrl.ToggleQuickBarAsync(Chart("sk-c"), true);
        await ctrl.ToggleAsync(Chart("sk-a"), false);
        await ctrl.SeedDefaultsOnceAsync(OfflineList());
        await ctrl.ReorderAsync(Chart("sk-a"), +1);

        await Assert.That(settings.EnabledWrites).IsEqualTo(1);
        await Assert.That(settings.OrderWrites).IsEqualTo(0);
        await Assert.That(settings.QuickBarWrites).IsEqualTo(0);
        await Assert.That(settings.MarkSeededCalls).IsEqualTo(0);
        await Assert.That(layers.OrderPushAttempts).IsEqualTo(0);
        await Assert.That(layers.Calls).IsEquivalentTo(["add:sk-a"]);
    }

    [Test]
    public async Task Enable_Many_Saves_Each_Setting_Once()
    {
        // First-run seeding switches the built-in pair on in one batch.
        var (ctrl, layers, settings, _, _) = New();
        int orderChanged = 0;
        ctrl.OnChartOrderChanged = () => orderChanged++;

        await ctrl.EnableAsync(OfflineList());

        await Assert.That(layers.Added).IsEquivalentTo(BuiltInIds, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(BuiltInIds);
        await Assert.That(settings.ChartOrder).IsEquivalentTo(BuiltInIds, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(BuiltInIds);
        await Assert.That(settings.EnabledWrites).IsEqualTo(1);
        await Assert.That(settings.OrderWrites).IsEqualTo(1);
        await Assert.That(settings.QuickBarWrites).IsEqualTo(1);
        await Assert.That(orderChanged).IsEqualTo(1);
    }

    [Test]
    public async Task Enable_Keeps_Saved_Charts_The_Server_Does_Not_List()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-bahamas"]);
        var (ctrl, _, settings, _, _) = New(saved);
        await ctrl.RestoreAsync(OfflineList());

        await ctrl.EnableAsync([Chart("sk-exumas")]);

        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["sk-bahamas", "sk-exumas"]);
    }

    [Test]
    public async Task A_Burst_Of_Failures_Is_One_Toast_Per_Message()
    {
        // Every add fails: three charts restored give one toast naming all
        // three, not three.
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b", "sk-c"]);
        var (ctrl, layers, _, _, errors) = New(saved);
        layers.FailAdds = int.MaxValue;

        await ctrl.RestoreAsync([Chart("sk-a", "Alpha"), Chart("sk-b", "Bravo"), Chart("sk-c", "Charlie")]);

        await Assert.That(errors).IsEquivalentTo([("Alpha, Bravo and Charlie", AddFailed)]);
    }

    [Test]
    public async Task Disable_Of_An_Undrawn_Unsaved_Chart_Does_Nothing()
    {
        // Nothing on the map and nothing saved: no chart call, no write.
        var (ctrl, layers, settings, _, _) = New();

        await ctrl.ToggleAsync(Chart("sk-a"), false);

        await Assert.That(layers.Removed).IsEmpty();
        await Assert.That(settings.EnabledWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Tick_After_An_Untick_Whose_Remove_Failed_Leaves_The_Chart_On()
    {
        // The layer was never taken off, so the tick has nothing to draw.
        var saved = new ChartFakeSettings(enabled: ["sk-a"], quickBar: ["sk-a"], order: ["sk-a"]);
        var (ctrl, layers, settings, _, _) = New(saved);
        await ctrl.RestoreAsync([Chart("sk-a")]);
        layers.FailRemoves = 1;

        await ctrl.ToggleQuickBarAsync(Chart("sk-a"), false);
        await ctrl.ToggleQuickBarAsync(Chart("sk-a"), true);

        await Assert.That(layers.Added).IsEquivalentTo(["sk-a"]);
        await Assert.That(layers.Removed).IsEmpty();
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["sk-a"]);
        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(["sk-a"]);
    }

    [Test]
    public async Task Untick_During_The_Ticks_Save_Stays_Off()
    {
        // The layer is on and the tick is still being saved when the helm
        // unticks. The untick takes the layer down, and the
        // tick's save must not bring the chart back on the next reload.
        var (ctrl, layers, settings, _, _) = New();
        var write = new TaskCompletionSource();
        settings.NextEnabledWriteGate = write;

        var tick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), true);
        await ctrl.ToggleQuickBarAsync(Chart("sk-a"), false);
        write.SetResult();
        await tick;

        await Assert.That(layers.Removed).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEmpty();
        await Assert.That(settings.QuickBarChartIds).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_Off_Whose_Remove_Fails_Is_Saved_And_The_Next_Off_Removes_The_Layer(bool quickBar)
    {
        // The layer stays for now (its chip still shows it), but the off is
        // the helm's choice and is saved; an unchanged list neither tries
        // the remove again nor repeats the toast.
        var saved = new ChartFakeSettings(enabled: ["sk-a"], quickBar: ["sk-a"], order: ["sk-a"]);
        var (ctrl, layers, settings, _, errors) = New(saved);
        await ctrl.RestoreAsync([Chart("sk-a", "Alpha")]);
        layers.FailRemoves = 1;
        Task Off() => quickBar
            ? ctrl.ToggleQuickBarAsync(Chart("sk-a", "Alpha"), false)
            : ctrl.ToggleAsync(Chart("sk-a", "Alpha"), false);

        await Off();
        await ctrl.RestoreAsync([Chart("sk-a", "Alpha")]);

        await Assert.That(errors).IsEquivalentTo(
            [("Alpha", "could not disable (no frame); it stays drawn; switch it off again to retry")]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(settings.EnabledChartIds).IsEmpty();
        await Assert.That(settings.QuickBarChartIds.Contains("sk-a")).IsEqualTo(!quickBar);

        await Off();
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(errors.Count).IsEqualTo(1);
    }

    // --- A drawn chart whose descriptor changed ---

    private static SignalkChart ChartAt(string id, string tileUrl) => new()
    {
        Identifier = id,
        Name = id,
        TilemapUrl = tileUrl,
        MinZoom = 1,
        MaxZoom = 18,
    };

    [Test]
    public async Task Restore_Rebuilds_A_Drawn_Chart_Whose_Descriptor_Changed()
    {
        // The charts plugin serves a chart from a new tile URL: the drawn
        // layer is rebuilt from the new descriptor and restacked in the
        // saved order.
        var saved = new ChartFakeSettings(enabled: ["sk-a", "osm"], order: ["sk-a", "osm"]);
        var (ctrl, layers, settings, _, _) = New(saved);
        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v1/{z}/{x}/{y}"), BuiltInCharts.All[0]]);
        layers.OrderPushes.Clear();

        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v2/{z}/{x}/{y}"), BuiltInCharts.All[0]]);

        await Assert.That(layers.Removed).IsEquivalentTo(["sk-a"]);
        await Assert.That(layers.TileUrlCalls[^1]).IsEqualTo("http://pi/v2/{z}/{x}/{y}");
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a", "osm"]);
        await Assert.That(layers.OrderPushes.Count).IsEqualTo(1);
        await Assert.That(layers.OrderPushes[0]).IsEquivalentTo(
            ["sk-a", "osm"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(settings.EnabledWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Restore_Leaves_An_Unchanged_Drawn_Chart_Alone()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, layers, _, _, _) = New(saved);
        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v1/{z}/{x}/{y}")]);
        layers.OrderPushes.Clear();

        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v1/{z}/{x}/{y}")]);

        await Assert.That(layers.Added.Count).IsEqualTo(1);
        await Assert.That(layers.Removed).IsEmpty();
        await Assert.That(layers.OrderPushes).IsEmpty();
    }

    [Test]
    public async Task A_Rebuild_Whose_Remove_Fails_Keeps_The_Old_Layer_Until_Off_And_On()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, layers, _, _, errors) = New(saved);
        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v1/{z}/{x}/{y}")]);
        layers.FailRemoves = 1;
        var v2 = ChartAt("sk-a", "http://pi/v2/{z}/{x}/{y}");

        await ctrl.RestoreAsync([v2]);

        await Assert.That(errors).IsEquivalentTo(
            [("sk-a", "could not update (no frame); the old one stays drawn; switch it off and on to retry")]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);

        await ctrl.ToggleAsync(v2, false);
        await ctrl.ToggleAsync(v2, true);
        await Assert.That(layers.TileUrlCalls).IsEquivalentTo(
            ["http://pi/v1/{z}/{x}/{y}", "http://pi/v2/{z}/{x}/{y}"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
    }

    // --- First-run seeding ---

    [Test]
    public async Task Seeding_Enables_The_Defaults_And_Marks_It_Done()
    {
        var (ctrl, _, settings, _, _) = New();
        List<SignalkChart> listed = [.. BuiltInCharts.All, Chart("sk-sea", "Bahamas Sea Map"), Chart("sk-other", "Exumas")];

        await ctrl.SeedDefaultsOnceAsync(listed);

        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm", "openseamap", "sk-sea"]);
        await Assert.That(settings.MarkSeededCalls).IsEqualTo(1);
    }

    [Test]
    public async Task Seeding_Runs_Once()
    {
        var saved = new ChartFakeSettings { ChartsSeeded = true };
        var (ctrl, layers, settings, _, _) = New(saved);

        await ctrl.SeedDefaultsOnceAsync(OfflineList());

        await Assert.That(layers.Added).IsEmpty();
        await Assert.That(settings.MarkSeededCalls).IsEqualTo(0);
    }

    [Test]
    public async Task Seeding_Without_A_List_Is_Not_Marked_Done()
    {
        // The page went away before any list arrived.
        var (ctrl, _, settings, _, _) = New();

        await ctrl.SeedDefaultsOnceAsync([]);

        await Assert.That(settings.MarkSeededCalls).IsEqualTo(0);
    }

    [Test]
    public async Task Seeding_After_The_Page_Went_Is_Not_Marked_Done()
    {
        // The page was left while the first list was still being fetched:
        // nothing is saved, so a later visit must seed again.
        var (ctrl, _, settings, _, _) = New();
        ctrl.MarkDisposed();

        await ctrl.SeedDefaultsOnceAsync(OfflineList());

        await Assert.That(settings.EnabledChartIds).IsEmpty();
        await Assert.That(settings.MarkSeededCalls).IsEqualTo(0);
    }

    [Test]
    public async Task Seeding_Left_During_Its_Save_Seeds_Again_Next_Visit_To_The_Same_Effect()
    {
        // The page goes while the defaults are being written: the choice
        // reached the settings, the mark didn't. The next visit seeds the
        // same charts again (no change) and marks it done.
        var saved = new ChartFakeSettings();
        var (ctrl, _, settings, _, _) = New(saved);
        var write = new TaskCompletionSource();
        settings.NextEnabledWriteGate = write;

        var seeding = ctrl.SeedDefaultsOnceAsync(OfflineList());
        ctrl.MarkDisposed();
        write.SetResult();
        await seeding;
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(BuiltInIds);
        await Assert.That(settings.MarkSeededCalls).IsEqualTo(0);

        var (nextVisit, _, _, _, _) = New(saved);
        await nextVisit.SeedDefaultsOnceAsync(OfflineList());

        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(BuiltInIds);
        await Assert.That(settings.MarkSeededCalls).IsEqualTo(1);
    }

    [Test]
    public async Task Seeding_Pushes_The_Saved_Order_With_The_Seeded_Charts()
    {
        // First run with a server sea map: OSM, OpenSeaMap and the sea map
        // are drawn at once, and their order slots are saved after. The order must
        // still reach the chart, or every seeded layer sits at the same z.
        var (ctrl, layers, settings, _, _) = New();
        List<SignalkChart> listed = [.. BuiltInCharts.All, Chart("sk-sea", "Bahamas Sea Map")];
        await ctrl.RestoreAsync(listed);

        await ctrl.SeedDefaultsOnceAsync(listed);

        await Assert.That(layers.OrderPushes[^1]).IsEquivalentTo(
            settings.ChartOrder, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(layers.OrderPushes[^1]).Contains("sk-sea");
    }

    [Test]
    public async Task Seeding_With_Slow_Storage_Pushes_The_Saved_Order()
    {
        // The same with storage answering after the layers are in: the
        // order slots land last.
        var (ctrl, layers, settings, _, _) = New();
        List<SignalkChart> listed = [.. BuiltInCharts.All, Chart("sk-sea", "Bahamas Sea Map")];
        await ctrl.RestoreAsync(listed);
        var write = new TaskCompletionSource();
        settings.NextEnabledWriteGate = write;

        var seeding = ctrl.SeedDefaultsOnceAsync(listed);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm", "openseamap", "sk-sea"]);
        write.SetResult();
        await seeding;

        await Assert.That(layers.OrderPushes[^1]).IsEquivalentTo(
            ["osm", "openseamap", "sk-sea"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Unordered_Charts_Get_Their_Slots_In_The_Servers_Order()
    {
        // Two saved charts without order slots, listed by the server as
        // b then a: their slots follow the server's order, not the saved
        // set's (IChartSettings.ChartOrder: unordered charts render in
        // server order).
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b"]);
        var (ctrl, _, settings, _, _) = New(saved);

        await ctrl.RestoreAsync([Chart("sk-b"), Chart("sk-a")]);

        await Assert.That(settings.ChartOrder).IsEquivalentTo(
            ["sk-b", "sk-a"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Failed_Order_Push_Reaches_The_Chart_With_The_Next_Save()
    {
        // Saved order a, b, x, c with a, b and c drawn. Moving b up is
        // fails, so the map keeps a, b, c. Moving a down across x leaves
        // the drawn charts ranked b, a, c, which is what the failed push
        // asked for; it must still reach the chart.
        var saved = new ChartFakeSettings(
            enabled: ["sk-a", "sk-b", "sk-c"], order: ["sk-a", "sk-b", "sk-x", "sk-c"]);
        var (ctrl, layers, _, _, errors) = New(saved);
        await ctrl.RestoreAsync([Chart("sk-a"), Chart("sk-b"), Chart("sk-x"), Chart("sk-c")]);
        layers.OrderPushes.Clear();
        layers.FailOrderPushes = 1;

        await ctrl.ReorderAsync(Chart("sk-b"), -1);
        await ctrl.ReorderAsync(Chart("sk-a"), +1);

        await Assert.That(errors.Select(e => e.name)).IsEquivalentTo(["stack"]);
        await Assert.That(layers.OrderPushes.Count).IsEqualTo(1);
        await Assert.That(layers.OrderPushes[0]).IsEquivalentTo(
            ["sk-b", "sk-x", "sk-a", "sk-c"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Seeding_Is_Done_Once_Its_Choice_Is_Saved_Even_If_Layers_Fail()
    {
        // A layer that fails is drawn from the saved choice on a later visit.
        var (ctrl, layers, settings, _, _) = New();
        layers.FailAdds = int.MaxValue;

        await ctrl.SeedDefaultsOnceAsync(OfflineList());

        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(BuiltInIds);
        await Assert.That(settings.MarkSeededCalls).IsEqualTo(1);
    }

    [Test]
    public async Task Restore_Skips_A_Chart_Without_A_Tile_Url()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, layers, settings, _, _) = New(saved);
        var chart = Chart("sk-a");
        chart.TilemapUrl = null;

        await ctrl.RestoreAsync([chart]);

        await Assert.That(layers.Added).IsEmpty();
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["sk-a"]);
    }

    // --- What the list says and what the helm chose ---

    [Test]
    public async Task A_Server_Chart_Claiming_A_Built_In_Id_Never_Takes_Over_Its_Layer()
    {
        // A chart source publishes its own "osm". The helm's saved OSM is
        // the built-in, and stays the built-in, whatever the list says.
        var saved = new ChartFakeSettings(enabled: ["osm"]);
        var (ctrl, layers, _, _, _) = New(saved);
        var impostor = ChartAt(BuiltInCharts.OsmIdentifier, "http://elsewhere/{z}/{x}/{y}");
        string builtInUrl = BuiltInCharts.All[0].GetTileUrl()!;

        await ctrl.RestoreAsync([.. BuiltInCharts.All, impostor]);
        await ctrl.RestoreAsync([impostor]);

        await Assert.That(layers.TileUrlCalls).IsEquivalentTo([builtInUrl]);
        await Assert.That(layers.Removed).IsEmpty();
    }

    [Test]
    public async Task A_Drawn_Chart_A_Later_List_Drops_Comes_Off_And_Stays_Saved()
    {
        // The server stops listing a drawn chart: its layer comes off (no
        // layer without a Layers row and chip), the choice stays saved,
        // and the chart is drawn again once a list carries it.
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b"]);
        var (ctrl, layers, settings, _, _) = New(saved);
        await ctrl.RestoreAsync(OnlineList("sk-a", "sk-b"));

        await ctrl.RestoreAsync(OnlineList("sk-b"));
        await Assert.That(layers.Removed).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-b"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["sk-a", "sk-b"]);
        // It doesn't just vanish: the helm is told, and the log says why.
        await Assert.That(_infos).IsEquivalentTo([("sk-a", "no longer offered by the server; hidden until it is back")]);
        await Assert.That(_log.Entries.Select(e => e.Level)).IsEquivalentTo([Microsoft.Extensions.Logging.LogLevel.Information]);

        await ctrl.RestoreAsync(OnlineList("sk-a", "sk-b"));
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a", "sk-b"]);
        await Assert.That(_infos.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Offs_During_The_Seed_Keep_It_Done()
    {
        // The helm switches both defaults off while the seed is being
        // saved: that is a choice, so the seed stays done and nothing is
        // saved on.
        var (ctrl, _, settings, _, _) = New();
        var write = new TaskCompletionSource();
        settings.NextEnabledWriteGate = write;

        var seeding = ctrl.SeedDefaultsOnceAsync(OfflineList());
        foreach (var chart in OfflineList()) await ctrl.ToggleAsync(chart, false);
        write.SetResult();
        await seeding;

        await Assert.That(settings.MarkSeededCalls).IsEqualTo(1);
        await Assert.That(settings.EnabledChartIds).IsEmpty();
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
    }

    // --- Format gate: only charts Ona can draw reach the chart ---

    private static SignalkChart VectorChart(string id) => new()
    {
        Identifier = id,
        Name = "Vector " + id,
        Type = "tilelayer",
        Format = "pbf",
        TilemapUrl = $"/signalk/chart-tiles/{id}/{{z}}/{{x}}/{{y}}",
    };

    [Test]
    public async Task Toggle_On_Vector_Chart_Is_Refused_With_One_Toast()
    {
        // The helm taps a pbf chart: one clear toast, no chart call, nothing
        // saved, so the chart is never "on" but blank.
        var (ctrl, layers, settings, _, errors) = New();

        await ctrl.ToggleAsync(VectorChart("v1"), true);

        await Assert.That(errors).IsEquivalentTo([("Vector v1", "only S-57 vector charts are supported")]);
        await Assert.That(layers.Calls).IsEmpty();
        await Assert.That(layers.OrderPushAttempts).IsEqualTo(0);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(ctrl.QuickBarCharts).IsEmpty();
        await Assert.That(settings.EnabledWrites + settings.QuickBarWrites + settings.OrderWrites).IsEqualTo(0);
        await Assert.That(ctrl.SavedNotDrawn).IsEmpty();
    }

    [Test]
    public async Task Toggle_On_Unsupported_Type_Is_Refused()
    {
        var (ctrl, layers, settings, _, errors) = New();
        var wms = Chart("w1");
        wms.Type = "WMS";

        await ctrl.ToggleAsync(wms, true);

        await Assert.That(errors).IsEquivalentTo([("Chart", "this chart format is not supported")]);
        await Assert.That(layers.Calls).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEmpty();
    }

    [Test]
    public async Task Enable_Refuses_Only_The_Charts_Ona_Cannot_Draw()
    {
        // One call with two vector charts and a raster one: the raster one
        // is drawn, the other two share one toast.
        var (ctrl, layers, settings, _, errors) = New();

        await ctrl.EnableAsync([VectorChart("v1"), Chart("r1"), VectorChart("v2")]);

        await Assert.That(errors).IsEquivalentTo([("Vector v1 and Vector v2", "only S-57 vector charts are supported")]);
        await Assert.That(layers.Added).IsEquivalentTo(["r1"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["r1"]);
        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(["r1"]);
        await Assert.That(settings.ChartOrder).IsEquivalentTo(["r1"]);
    }

    [Test]
    public async Task Toggle_Off_Vector_Chart_Is_Never_Refused()
    {
        // Off is always allowed, so a saved chart Ona can't draw can still
        // be let go of.
        var saved = new ChartFakeSettings(enabled: ["v1"]);
        var (ctrl, _, settings, _, errors) = New(saved);

        await ctrl.ToggleAsync(VectorChart("v1"), false);

        await Assert.That(errors).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEmpty();
    }

    [Test]
    public async Task Quick_Bar_Tick_Vector_Chart_Is_Refused_With_One_Toast()
    {
        // The Layers checkbox is disabled for such a chart; any other path
        // to a tick must not leave a chip that can only toast.
        var (ctrl, layers, settings, _, errors) = New();
        int versionBefore = ctrl.QuickBarVersion;

        await ctrl.ToggleQuickBarAsync(VectorChart("v1"), true);

        await Assert.That(errors.Count).IsEqualTo(1);
        await Assert.That(layers.Calls).IsEmpty();
        await Assert.That(ctrl.QuickBarCharts).IsEmpty();
        await Assert.That(ctrl.QuickBarVersion).IsEqualTo(versionBefore);
        await Assert.That(settings.QuickBarWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Restore_Skips_A_Saved_Vector_Chart_Quietly_And_Keeps_It_Saved()
    {
        // The saved set names a pbf chart. On reload the raster chart comes
        // back and the vector one is skipped without a toast (its Layers row
        // shows the badge); it stays saved, so a later fix brings it back,
        // and gets no chip or order slot meanwhile.
        var saved = new ChartFakeSettings(enabled: ["v1", "r1"]);
        var (ctrl, layers, settings, _, errors) = New(saved);

        await ctrl.RestoreAsync([VectorChart("v1"), Chart("r1")]);

        await Assert.That(errors).IsEmpty();
        await Assert.That(_infos).IsEmpty();
        await Assert.That(layers.Added).IsEquivalentTo(["r1"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["r1"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["v1", "r1"]);
        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(["r1"]);
        await Assert.That(settings.ChartOrder).IsEquivalentTo(["r1"]);
    }

    [Test]
    public async Task A_Refused_Saved_Id_Survives_Later_Writes()
    {
        // Every later on / off rewrites the saved set; the refused id must
        // survive them all.
        var saved = new ChartFakeSettings(enabled: ["v1", "r1"]);
        var (ctrl, _, settings, _, _) = New(saved);
        await ctrl.RestoreAsync([VectorChart("v1"), Chart("r1"), Chart("r2")]);

        await ctrl.ToggleAsync(Chart("r2"), true);
        await ctrl.ToggleAsync(Chart("r1"), false);

        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["v1", "r2"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["r2"]);
    }

    [Test]
    public async Task A_Saved_Chart_Comes_Back_Once_Its_Descriptor_Can_Be_Drawn()
    {
        // First list: the descriptor is refused, the id kept. A later list
        // (the server fixed the chart's metadata) draws it, quietly, with
        // a chip and an order slot.
        var saved = new ChartFakeSettings(enabled: ["c1"]);
        var (ctrl, layers, settings, _, errors) = New(saved);
        var refused = Chart("c1");
        refused.Type = "WMS";
        await ctrl.RestoreAsync([refused, Chart("r1")]);
        await Assert.That(layers.Added).IsEmpty();

        await ctrl.RestoreAsync([Chart("c1"), Chart("r1")]);

        await Assert.That(errors).IsEmpty();
        await Assert.That(layers.Added).IsEquivalentTo(["c1"]);
        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(["c1"]);
        await Assert.That(settings.ChartOrder).IsEquivalentTo(["c1"]);
    }

    [Test]
    public async Task Disable_Forgets_A_Refused_Saved_Id()
    {
        // An explicit off is the helm letting go of the chart.
        var saved = new ChartFakeSettings(enabled: ["v1"]);
        var (ctrl, _, settings, _, _) = New(saved);
        await ctrl.RestoreAsync([VectorChart("v1")]);

        await ctrl.ToggleAsync(VectorChart("v1"), false);

        await Assert.That(settings.EnabledChartIds).IsEmpty();
        await Assert.That(ctrl.SavedNotDrawn).IsEmpty();
    }

    [Test]
    [Arguments("https://api.mapbox.com/v4/mapbox.satellite/{z}/{x}/{y}@2x.jpg90?access_token=pk.abc", null, null)]
    [Arguments("https://t.example/tile.php?z={z}&x={x}&y={y}", null, null)]
    [Arguments("https://t.example/{z}/{x}/{y}.gif", null, null)]
    [Arguments("/signalk/chart-tiles/c/{z}/{x}/{y}", "tilelayer", "image/jpg")]
    [Arguments("/signalk/chart-tiles/c/{z}/{x}/{y}", "xyz", "gif")]
    public async Task Toggle_On_Raster_Variants_Reaches_The_Chart(string url, string? type, string? format)
    {
        // Tile servers name raster tiles freely; none of these may be refused.
        var (ctrl, layers, settings, _, errors) = New();
        var chart = new SignalkChart { Identifier = "c", Name = "C", TilemapUrl = url, Type = type, Format = format };

        await ctrl.ToggleAsync(chart, true);

        await Assert.That(errors).IsEmpty();
        await Assert.That(layers.Added).IsEquivalentTo(["c"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["c"]);
    }

    [Test]
    public async Task A_Drawn_Chart_Re_Described_As_Vector_Comes_Off_With_A_Notice()
    {
        // The server re-lists a drawn chart as vector tiles: the raster
        // layer would draw it blank, so it comes off; the helm is told and
        // the choice stays saved.
        var saved = new ChartFakeSettings(enabled: ["c1"]);
        var (ctrl, layers, settings, _, _) = New(saved);
        await ctrl.RestoreAsync([Chart("c1")]);
        var vector = Chart("c1");
        vector.Format = "pbf";

        await ctrl.RestoreAsync([vector]);

        await Assert.That(layers.Removed).IsEquivalentTo(["c1"]);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(_infos).IsEquivalentTo([("Chart", "only S-57 vector charts are supported; hidden")]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["c1"]);
    }

    [Test]
    public async Task Seeding_Skips_A_Sea_Map_Ona_Cannot_Draw()
    {
        // A vector "sea map" would only be refused with a toast on the
        // helm's first visit.
        var (ctrl, layers, settings, _, errors) = New();
        var vectorSeaMap = VectorChart("v1");
        vectorSeaMap.Name = "Bahamas sea map";
        List<SignalkChart> listed = [.. BuiltInCharts.All, vectorSeaMap];
        await ctrl.RestoreAsync(listed);

        await ctrl.SeedDefaultsOnceAsync(listed);

        await Assert.That(errors).IsEmpty();
        await Assert.That(ChartLayerController.IsSeedDefault(vectorSeaMap)).IsFalse();
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo([BuiltInCharts.OsmIdentifier, BuiltInCharts.OpenSeaMapIdentifier]);
        await Assert.That(layers.Added).DoesNotContain("v1");
    }

    // --- Saved, not drawn (the Layers rows with an explicit remove) ---

    [Test]
    public async Task Saved_Not_Drawn_Lists_Each_Saved_Chart_That_Cannot_Be_Drawn_And_Why()
    {
        // OSM draws, a saved vector chart is listed but refused, two saved
        // server charts aren't listed. Listed rows come first in catalog
        // order, then the unlisted ones by id.
        var saved = new ChartFakeSettings(enabled: ["osm", "sk-zulu", "v1", "sk-alpha"]);
        var (ctrl, _, _, _, _) = New(saved);

        await ctrl.RestoreAsync([.. BuiltInCharts.All, VectorChart("v1")]);

        await Assert.That(ctrl.SavedNotDrawn).IsEquivalentTo(
            [
                new ChartLayerController.SavedChart("v1", "Vector v1", "only S-57 vector charts are supported"),
                new ChartLayerController.SavedChart("sk-alpha", "sk-alpha", "not offered by the server right now"),
                new ChartLayerController.SavedChart("sk-zulu", "sk-zulu", "not offered by the server right now"),
            ],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Saved_Not_Drawn_Names_A_Listed_Chart_Without_A_Tile_Address()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, _, _, _, _) = New(saved);
        var chart = Chart("sk-a", "Bahamas");
        chart.TilemapUrl = null;

        await ctrl.RestoreAsync([chart]);

        await Assert.That(ctrl.SavedNotDrawn).IsEquivalentTo(
            [new ChartLayerController.SavedChart("sk-a", "Bahamas", "the server gives no tile address for it")]);
    }

    [Test]
    public async Task Saved_Not_Drawn_Is_Empty_Before_The_First_List()
    {
        // Before the catalog answers every saved chart is unlisted; that
        // says nothing about the server yet.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, _, _, _, _) = New(saved);

        await Assert.That(ctrl.SavedNotDrawn).IsEmpty();
    }

    [Test]
    public async Task Saved_Not_Drawn_Follows_The_List_And_The_Choices()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, _, _, _, _) = New(saved);
        await ctrl.RestoreAsync(OfflineList());
        await Assert.That(ctrl.SavedNotDrawn.Select(r => r.Id)).IsEquivalentTo(["sk-a"]);

        // The server comes up and lists it: drawn, so no row.
        await ctrl.RestoreAsync(OnlineList("sk-a"));
        await Assert.That(ctrl.SavedNotDrawn).IsEmpty();

        // A chart saved by a tap while offline gets a row.
        await ctrl.RestoreAsync(OfflineList());
        await ctrl.ToggleAsync(Chart("sk-b"), true);
        await Assert.That(ctrl.SavedNotDrawn.Select(r => r.Id)).IsEquivalentTo(["sk-a", "sk-b"]);
    }

    [Test]
    public async Task Saved_Not_Drawn_Leaves_Out_A_Chart_Whose_Layer_Only_Fails()
    {
        // A listed raster chart whose layer fails keeps its own Layers row;
        // it isn't one the helm needs to remove.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, layers, _, _, _) = New(saved);
        layers.FailAdds = 1;

        await ctrl.RestoreAsync(OnlineList("sk-a"));

        await Assert.That(ctrl.SavedNotDrawn).IsEmpty();
    }

    [Test]
    public async Task Remove_Saved_Forgets_The_Choice_And_The_Chip()
    {
        // The chart was deleted from the server for good: the explicit
        // remove stops it coming back on every boot.
        var saved = new ChartFakeSettings(enabled: ["sk-gone", "osm"], quickBar: ["sk-gone", "osm"]);
        var (ctrl, layers, settings, _, errors) = New(saved);
        await ctrl.RestoreAsync(OfflineList());
        int version = ctrl.QuickBarVersion;

        await ctrl.RemoveSavedAsync("sk-gone");

        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm"]);
        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(["osm"]);
        await Assert.That(ctrl.QuickBarVersion).IsEqualTo(version + 1);
        await Assert.That(ctrl.SavedNotDrawn).IsEmpty();
        await Assert.That(layers.Removed).IsEmpty();
        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task A_Chart_That_Won_t_Go_Is_Told_Of_By_Its_Name_Though_No_Longer_Listed()
    {
        // Nothing but its last add says what the chart is called.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, layers, _, _, errors) = New(saved);
        await ctrl.RestoreAsync([Chart("sk-a", "Alpha")]);
        layers.FailRemoves = int.MaxValue;

        await ctrl.RestoreAsync([]);

        await Assert.That(errors.Select(e => e.name)).IsEquivalentTo(["Alpha"]);
        await Assert.That(errors[0].msg).StartsWith("could not disable");
    }

    [Test]
    public async Task A_Tap_Is_Judged_By_The_Listed_Descriptor()
    {
        // A chip rendered before the list re-described the chart as vector
        // tiles: the tap is refused by what the list says now. And the
        // other way round, a chart the list now lists as raster is drawn.
        var (ctrl, layers, settings, _, errors) = New();
        var raster = Chart("c1");
        var vector = Chart("c1");
        vector.Format = "pbf";
        await ctrl.RestoreAsync([vector, Chart("c2")]);

        await ctrl.ToggleAsync(raster, true);
        await Assert.That(errors.Select(e => e.msg)).IsEquivalentTo(["only S-57 vector charts are supported"]);
        await Assert.That(settings.EnabledChartIds).IsEmpty();

        var vectorC2 = Chart("c2");
        vectorC2.Format = "pbf";
        await ctrl.ToggleAsync(vectorC2, true);
        await Assert.That(layers.Added).IsEquivalentTo(["c2"]);
    }

    // --- The vector base map ---

    private static SignalkChart VectorBase(string? url = "https://tiles.example/{z}/{x}/{y}.pbf") =>
        BuiltInCharts.VectorBase(url);

    [Test]
    public async Task The_Vector_Base_Map_Starts_Below_Every_Chart()
    {
        // Its land areas would hide a nautical chart drawn already.
        var saved = new ChartFakeSettings(enabled: ["osm", "sk-a"], quickBar: ["osm", "sk-a"], order: ["osm", "sk-a"]);
        var (ctrl, layers, settings, _, errors) = New(saved);
        await ctrl.RestoreAsync([.. BuiltInCharts.All, VectorBase(), Chart("sk-a"), Chart("sk-b")]);

        await ctrl.EnableAsync([Chart("sk-b"), VectorBase()]);

        await Assert.That(string.Join(",", settings.ChartOrder)).IsEqualTo("osm-vector,osm,sk-a,sk-b");
        await Assert.That(layers.Added).Contains("osm-vector");
        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task An_S57_Chart_Goes_On_Top_And_Is_Drawn_By_Its_Style()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a"], quickBar: ["sk-a"], order: ["osm", "sk-a"]);
        var (ctrl, layers, settings, toasts, errors) = New(saved);
        var enc = Chart("enc");
        (enc.Type, enc.Format, enc.MinZoom, enc.MaxZoom) = ("S-57", "pbf", 9, 16);
        await ctrl.RestoreAsync([.. BuiltInCharts.All, Chart("sk-a"), enc]);

        await ctrl.ToggleAsync(enc, true);

        await Assert.That(string.Join(",", settings.ChartOrder)).IsEqualTo("osm,sk-a,enc");
        await Assert.That(layers.VectorStyleCalls[^1]).IsEqualTo("s57");
        await Assert.That((layers.MinZoomCalls[^1], layers.MaxZoomCalls[^1], layers.OverlayCalls[^1])).IsEqualTo((9, 16, false));
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a", "enc"]);
        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task The_Vector_Base_Map_Is_Drawn_By_Its_Style_From_Zoom_0()
    {
        var (ctrl, layers, _, _, _) = New(new ChartFakeSettings(enabled: ["osm-vector", "openseamap"]));
        await ctrl.RestoreAsync([VectorBase(), .. BuiltInCharts.All]);

        await Assert.That(layers.Added).IsEquivalentTo(["osm-vector", "openseamap"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(layers.VectorStyleCalls).IsEquivalentTo(["osm-base", null], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(layers.MinZoomCalls).IsEquivalentTo([0, 1], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Vector_Base_Map_Takes_The_Raster_Ones_Place_And_Gives_It_Back()
    {
        // The raster map covers all of the vector one below it.
        var saved = new ChartFakeSettings(enabled: ["osm", "sk-a"], quickBar: ["osm", "sk-a"], order: ["osm", "sk-a"]);
        var (ctrl, layers, settings, _, errors) = New(saved);
        List<SignalkChart> list = [.. BuiltInCharts.All, VectorBase(), Chart("sk-a")];
        await ctrl.RestoreAsync(list);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm", "sk-a"]);

        await ctrl.ToggleAsync(VectorBase(), true);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm-vector", "sk-a"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm", "osm-vector", "sk-a"]);

        // It has no address: better the raster one than none.
        await ctrl.RestoreAsync([.. BuiltInCharts.All, VectorBase(null), Chart("sk-a")]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm", "sk-a"]);
        await ctrl.RestoreAsync(list);

        // Off by its chip.
        await ctrl.ToggleAsync(VectorBase(), false);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm", "sk-a"]);
        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task The_Raster_Base_Map_Stays_While_The_Vector_One_Fails()
    {
        var (ctrl, layers, settings, _, errors) = New(new ChartFakeSettings(enabled: ["osm"]));
        await ctrl.RestoreAsync([.. BuiltInCharts.All, VectorBase()]);
        layers.FailAdds = 1;

        await ctrl.ToggleAsync(VectorBase(), true);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm"]);
        await Assert.That(layers.Removed).IsEmpty();
        await Assert.That(errors.Select(e => e.name)).IsEquivalentTo(["OpenStreetMap vector"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm", "osm-vector"]);

        // The next tap draws it, and the raster one gives way.
        await ctrl.ToggleAsync(VectorBase(), true);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm-vector"]);
    }

    [Test]
    public async Task The_Raster_Base_Map_Is_Drawn_When_The_Vector_One_Fails_At_The_Start()
    {
        var (ctrl, layers, _, _, _) = New(new ChartFakeSettings(enabled: ["osm", "osm-vector"]));
        layers.FailAdds = 1;

        await ctrl.RestoreAsync([.. BuiltInCharts.All, VectorBase()]);

        await Assert.That(layers.Calls).IsEquivalentTo(["add:osm-vector", "add:osm"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm"]);
    }

    [Test]
    public async Task The_Base_Maps_Name_Each_Other_To_Take_Over()
    {
        // The chart then keeps the old one until the new one covers the view.
        var (ctrl, layers, _, _, _) = New(new ChartFakeSettings(enabled: ["osm", "sk-a"]));
        await ctrl.RestoreAsync([.. BuiltInCharts.All, VectorBase(), Chart("sk-a")]);

        await ctrl.ToggleAsync(VectorBase(), true);
        await ctrl.ToggleAsync(VectorBase(), false);
        await ctrl.ToggleAsync(Chart("sk-a"), false);

        await Assert.That(layers.Removed).IsEquivalentTo(["osm", "osm-vector", "sk-a"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(layers.CoveredByCalls).IsEquivalentTo(["osm-vector", "osm", null], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Raster_Base_Map_Switched_On_Switches_The_Vector_One_Off()
    {
        var (ctrl, _, settings, _, _) = New(new ChartFakeSettings(enabled: ["osm", "osm-vector"]));
        List<SignalkChart> list = [.. BuiltInCharts.All, VectorBase()];
        await ctrl.RestoreAsync(list);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm-vector"]);

        await ctrl.ToggleAsync(list[0], true);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm"]);
    }

    [Test]
    public async Task The_Vector_Base_Map_Without_An_Address_Is_Kept_And_Drawn_Once_It_Has_One()
    {
        // First start at sea: no internet and no saved address.
        const string Waiting = "looking up its tiles; it appears once the internet answers";
        var (ctrl, layers, settings, _, errors) = New(new ChartFakeSettings(enabled: ["osm"]));
        await ctrl.RestoreAsync([.. BuiltInCharts.All, VectorBase(null)]);

        await ctrl.ToggleQuickBarAsync(VectorBase(null), true);

        await Assert.That(_infos).IsEquivalentTo([("OpenStreetMap vector", Waiting)]);
        await Assert.That(errors).IsEmpty();
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm"]);
        await Assert.That(settings.EnabledChartIds).Contains("osm-vector");
        await Assert.That(_vectorBaseWanted).IsTrue();
        await Assert.That(ctrl.SavedNotDrawn).IsEquivalentTo(
            [new ChartLayerController.SavedChart("osm-vector", "OpenStreetMap vector", Waiting)]);

        await ctrl.RestoreAsync([.. BuiltInCharts.All, VectorBase()]);

        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm-vector"]);
        await Assert.That(ctrl.SavedNotDrawn).IsEmpty();
    }

    [Test]
    public async Task The_Raster_Base_Map_Switched_On_Ends_The_Wait_For_The_Vector_One()
    {
        // Else the vector one would replace it whenever the address comes.
        var (ctrl, _, settings, _, _) = New(new ChartFakeSettings(enabled: ["osm-vector"]));
        await ctrl.RestoreAsync([.. BuiltInCharts.All, VectorBase(null)]);
        await Assert.That(ctrl.SavedNotDrawn.Count).IsEqualTo(1);

        await ctrl.ToggleAsync(BuiltInCharts.All[0], true);

        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm"]);
        await Assert.That(ctrl.SavedNotDrawn).IsEmpty();
        await ctrl.RestoreAsync([.. BuiltInCharts.All, VectorBase()]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm"]);
    }

    /// <summary>Every way the vector base map is switched off.</summary>
    public static IEnumerable<(string Name, Func<ChartLayerController, Task> Off)> WaysOff() =>
    [
        ("its chip", c => c.ToggleAsync(VectorBase(), false)),
        ("its Layers tick", c => c.ToggleQuickBarAsync(VectorBase(), false)),
        ("its saved row", c => c.RemoveSavedAsync("osm-vector")),
        ("the raster map", c => c.EnableAsync([BuiltInCharts.All[0]])),
    ];

    [Test]
    [MethodDataSource(nameof(WaysOff))]
    public async Task Whether_The_Vector_Base_Map_Is_Wanted_Is_Told_Before_It_Is_Saved(string name, Func<ChartLayerController, Task> off)
    {
        var (ctrl, _, settings, _, _) = New();
        SignalkChart[] list = [.. BuiltInCharts.All, VectorBase()];
        await ctrl.RestoreAsync(list);
        await ctrl.SeedDefaultsOnceAsync(list);
        await Assert.That(_vectorBaseWanted).IsFalse();

        // Storage takes its time.
        settings.NextEnabledWriteGate = new TaskCompletionSource();
        var gate = settings.NextEnabledWriteGate;
        var switchedOn = ctrl.EnableAsync([VectorBase()]);
        await Assert.That(_vectorBaseWanted).IsTrue();
        gate.SetResult();
        await switchedOn;

        await off(ctrl);
        await Assert.That(_vectorBaseWanted).IsFalse().Because(name);
    }

    [Test]
    public async Task The_Vector_Base_Map_Is_Not_Switched_On_For_The_Helm() =>
        await Assert.That(ChartLayerController.IsSeedDefault(VectorBase())).IsFalse();
}
