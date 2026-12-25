using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the chart enable / restore / quick-bar / reorder lifecycle.
/// The restore tests guard the helm's saved choice across a boot with
/// the Signal K server offline and across reloads; the reorder +
/// ApplyOrder bits guard the up/down arrows against a stale order.
/// </summary>
[TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
public class ChartLayerControllerTests
{
    private sealed class FakeOverlaysJs : IMapOverlaysJs
    {
        public List<string> Added { get; } = [];
        public List<string> Removed { get; } = [];
        public List<string[]> OrderPushes { get; } = [];

        /// <summary>Every add and remove call, refused or not, in call
        /// order ("add:id", "remove:id").</summary>
        public List<string> Calls { get; } = [];

        public Microsoft.JSInterop.JSException? NextAddError { get; set; }
        public Microsoft.JSInterop.JSException? NextRemoveError { get; set; }
        public Microsoft.JSInterop.JSException? NextOrderError { get; set; }

        /// <summary>How many of the next adds / removes JS refuses.</summary>
        public int FailAdds { get; set; }
        public int FailRemoves { get; set; }

        /// <summary>Every add call, refused or not.</summary>
        public int AddAttempts { get; private set; }

        /// <summary>How many of the next order pushes JS refuses, and every
        /// order push call, refused or not.</summary>
        public int FailOrderPushes { get; set; }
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

        /// <summary>Records the most recent opacity arg. Built-in OSM
        /// is 1.0 (basemap); OpenSeaMap is 0.8 (transparent overlay);
        /// SK charts default 0.8.</summary>
        public List<double> OpacityCalls { get; } = [];

        /// <summary>Records min / max zoom and bounds. Lets tests pin
        /// the controller's positive-int guard for hostile MaxZoom
        /// values and bounds forwarding.</summary>
        public List<int> MinZoomCalls { get; } = [];
        public List<int> MaxZoomCalls { get; } = [];
        public List<double[]?> BoundsCalls { get; } = [];
        public List<bool> OverlayCalls { get; } = [];
        public List<string?> VectorStyleCalls { get; } = [];

        public Task AddChartLayerAsync(string id, string tileUrl, int minZoom, int maxZoom, double opacity, double[]? bounds, int upscaleLevels, string attribution, bool overlay, string? vectorStyle = null)
        {
            SingleThreadedExecutor.RequireOneThread();
            AddAttempts++;
            Calls.Add("add:" + id);
            if (NextAddError is not null) { var e = NextAddError; NextAddError = null; throw e; }
            if (FailAdds > 0) { FailAdds--; throw new Microsoft.JSInterop.JSException("addLayer is undefined"); }
            Added.Add(id);
            UpscaleLevelsCalls.Add(upscaleLevels);
            AttributionCalls.Add(attribution);
            TileUrlCalls.Add(tileUrl);
            OpacityCalls.Add(opacity);
            MinZoomCalls.Add(minZoom);
            MaxZoomCalls.Add(maxZoom);
            BoundsCalls.Add(bounds);
            OverlayCalls.Add(overlay);
            VectorStyleCalls.Add(vectorStyle);
            return AddGates.TryGetValue(id, out var gate) ? gate.Task : Task.CompletedTask;
        }

        /// <summary>Holds the add of a chart id open until the test
        /// completes the source, so a test can act while that JS
        /// round-trip is in flight.</summary>
        public Dictionary<string, TaskCompletionSource> AddGates { get; } = [];

        public Task RemoveChartLayerAsync(string id)
        {
            SingleThreadedExecutor.RequireOneThread();
            Calls.Add("remove:" + id);
            if (NextRemoveError is not null) { var e = NextRemoveError; NextRemoveError = null; throw e; }
            if (FailRemoves > 0) { FailRemoves--; throw new Microsoft.JSInterop.JSException("removeLayer is undefined"); }
            Removed.Add(id);
            return RemoveGates.TryGetValue(id, out var gate) ? gate.Task : Task.CompletedTask;
        }

        /// <summary>Same as <see cref="AddGates"/>, for removes.</summary>
        public Dictionary<string, TaskCompletionSource> RemoveGates { get; } = [];

        public Task SetChartLayerOrderAsync(string[] orderedIds)
        {
            SingleThreadedExecutor.RequireOneThread();
            OrderPushAttempts++;
            if (NextOrderError is not null) { var e = NextOrderError; NextOrderError = null; throw e; }
            if (FailOrderPushes > 0) { FailOrderPushes--; throw new Microsoft.JSInterop.JSException("setZIndex is undefined"); }
            OrderPushes.Add(orderedIds);
            if (NextOrderGate is null) return Task.CompletedTask;
            var gate = NextOrderGate;
            NextOrderGate = null;
            return gate.Task;
        }

        /// <summary>Holds the next order push open until the test
        /// completes the source.</summary>
        public TaskCompletionSource? NextOrderGate { get; set; }

        // The controller's contract: only the chart methods above.
        public Task SetWeatherOverlayAsync(string tileUrl, double opacity) => throw NotAChartCall();
        public Task SetWeatherOverlayOpacityAsync(double opacity) => throw NotAChartCall();
        public Task ClearWeatherOverlayAsync() => throw NotAChartCall();
        public Task SetColoredTrackAsync(OnaPlotter.Utilities.TrackPolylineRun[] runs) => throw NotAChartCall();
        public Task SetServerTrackAsync(double[][] coords, bool clipToBounds) => throw NotAChartCall();
        public Task SetServerTrackClipToBoundsAsync(bool enabled) => throw NotAChartCall();
        public Task ClearServerTrackAsync() => throw NotAChartCall();
        public Task SetChartFilterAsync(string cssFilter) => throw NotAChartCall();

        private static InvalidOperationException NotAChartCall() =>
            new("ChartLayerController calls only the IMapOverlaysJs chart methods");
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
        public IReadOnlyList<string> ChartOrder
        {
            get
            {
                SingleThreadedExecutor.RequireOneThread();
                return _order;
            }
        }

        public Task MarkChartsSeededAsync()
        {
            MarkSeededCalls++;
            ChartsSeeded = true;
            return Task.CompletedTask;
        }

        public Task SetEnabledChartsAsync(IEnumerable<string> ids)
        {
            SingleThreadedExecutor.RequireOneThread();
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
            SingleThreadedExecutor.RequireOneThread();
            QuickBarWrites++;
            _quickBar = new HashSet<string>(ids, StringComparer.Ordinal);
            return Task.CompletedTask;
        }

        public Task SetChartOrderAsync(IEnumerable<string> ids)
        {
            SingleThreadedExecutor.RequireOneThread();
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
        public bool ExpandAllHud => false;
        public bool ShowAutopilotHud => false;
        public bool ShowRadarHud => false;
        public bool ShowWeatherHud => true;
        public bool RouteForecastLabels => true;
        public bool ShowDefaultHud => true;
        public double OwnCogVectorMinutes => 10.0;
        public double AisCogVectorMinutes => 10.0;
        public double AisInactiveMinutes => 5.0;
        public double AisRemoveMinutes => 10.0;
        public Task SetMapOrientationAsync(string v) => Task.CompletedTask;
        public Task SetShipOrientationSourceAsync(string v) => Task.CompletedTask;
        public Task SetFollowBoatAsync(bool v) => Task.CompletedTask;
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
        public Task SetExpandAllHudAsync(bool v) => Task.CompletedTask;
        public Task SetShowAutopilotHudAsync(bool v) => Task.CompletedTask;
        public Task SetShowRadarHudAsync(bool v) => Task.CompletedTask;
        public Task SetShowWeatherHudAsync(bool v) => Task.CompletedTask;
        public Task SetRouteForecastLabelsAsync(bool v) => Task.CompletedTask;
        public Task SetShowDefaultHudAsync(bool v) => Task.CompletedTask;
        public Task SetOwnCogVectorMinutesAsync(double v) => Task.CompletedTask;
        public Task SetAisCogVectorMinutesAsync(double v) => Task.CompletedTask;
        public Task SetAisInactiveMinutesAsync(double v) => Task.CompletedTask;
        public Task SetAisRemoveMinutesAsync(double v) => Task.CompletedTask;
    }

    /// <summary>The clock the controller's retry waits run on; tests
    /// that make JS refuse a call advance it.</summary>
    private readonly TimerAwareFakeTimeProvider _time = new(TestClock.FixedUtcNow);

    /// <summary>Info toasts and log entries of the controller under test.</summary>
    private readonly List<(string name, string msg)> _infos = [];
    private readonly RecordingLogger<ChartLayerController> _log = new();

    /// <summary>Moves the clock in small steps until <paramref name="task"/>
    /// is done (retry waits, toast windows); throws if it never is.</summary>
    private async Task DriveAsync(Task task, int maxSteps = 200)
    {
        for (int i = 0; i < maxSteps && !task.IsCompleted; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Yield();
        }
        await task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>Lets a pending toast window run out.</summary>
    private void FlushToasts() => _time.Advance(ChartLayerController.ToastWindow);

    private (ChartLayerController ctrl, FakeOverlaysJs js, ChartFakeSettings settings, DisplayFakeSettings display, List<(string name, string msg)> errors)
        New(ChartFakeSettings? saved = null)
    {
        var js = new FakeOverlaysJs();
        var settings = saved ?? new ChartFakeSettings();
        var display = new DisplayFakeSettings();
        var errors = new List<(string, string)>();
        var ctrl = new ChartLayerController(js, settings, display, _time, _log,
            (name, msg) => errors.Add((name, msg)), (name, msg) => _infos.Add((name, msg)));
        return (ctrl, js, settings, display, errors);
    }

    [Test]
    public async Task Callers_Waiting_On_The_Same_Loop_Resume_One_At_A_Time()
    {
        // A restore and two taps wait on one chart's loop. When its add
        // answers, .NET runs the extra waiters' continuations on the thread
        // pool; in the browser that pool is the one thread, so they run
        // after the current step. The class runs on SingleThreadedExecutor,
        // the same model, and every fake the controller calls throws if it
        // runs off that thread: two threads at once corrupt the controller's
        // dictionaries (a null loop in SettleAsync).
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;
        var restore = ctrl.RestoreAsync([Chart("sk-a")]);
        var tap = ctrl.ToggleAsync(Chart("sk-a"), true);
        var tick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), true);

        gate.SetResult();
        await Task.WhenAll(restore, tap, tick);

        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(TaskScheduler.Current).IsNotEqualTo(TaskScheduler.Default);
    }

    [Test]
    public async Task Toggle_On_Adds_Layer_And_Persists_Enabled()
    {
        var (ctrl, js, settings, _, _) = New();

        await ctrl.ToggleAsync(Chart("c1"), true);

        await Assert.That(js.Added).IsEquivalentTo(["c1"]);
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
        var (ctrl, js, settings, _, _) = New();

        await ctrl.ToggleAsync(Chart("c1"), true);

        await Assert.That(ctrl.QuickBarCharts.Contains("c1")).IsTrue();
        await Assert.That(settings.ChartOrder).Contains("c1");
    }

    [Test]
    public async Task Toggle_Off_Removes_Layer_And_Persists()
    {
        var (ctrl, js, settings, _, _) = New();
        await ctrl.ToggleAsync(Chart("c1"), true);

        await ctrl.ToggleAsync(Chart("c1"), false);

        await Assert.That(js.Removed).IsEquivalentTo(["c1"]);
        await Assert.That(ctrl.EnabledCharts.Contains("c1")).IsFalse();
        await Assert.That(settings.EnabledChartIds.Contains("c1")).IsFalse();
    }

    [Test]
    public async Task Toggle_On_PassesOpacityFromChart()
    {
        var (ctrl, js, _, _, _) = New();
        var chart = Chart("c1");
        chart.Opacity = 1.0;

        await ctrl.ToggleAsync(chart, true);

        await Assert.That(js.OpacityCalls[0]).IsEqualTo(1.0);
    }

    [Test]
    public async Task Toggle_On_PassesOverlayFlagFromChart()
    {
        // OpenSeaMap must be drawn as an overlay (above weather radar);
        // a plain SK chart stays a base chart.
        var (ctrl, js, _, _, _) = New();

        await ctrl.ToggleAsync(BuiltInCharts.All.First(c => c.Identifier == BuiltInCharts.OpenSeaMapIdentifier), true);
        await ctrl.ToggleAsync(Chart("c1"), true);

        await Assert.That(js.OverlayCalls).IsEquivalentTo([true, false]);
    }

    [Test]
    public async Task Toggle_On_TrustedAttribution_PassesThroughRaw()
    {
        // Built-in OSM / OpenSeaMap entries ship IsTrustedAttribution
        // = true so their hardcoded ODbL credits keep their clickable
        // links. The sanitizer must not strip them.
        var (ctrl, js, _, _, _) = New();
        var chart = Chart("c1");
        chart.Attribution = "<a href=\"https://x\">© X</a>";
        chart.IsTrustedAttribution = true;

        await ctrl.ToggleAsync(chart, true);

        await Assert.That(js.AttributionCalls[0]).IsEqualTo(chart.Attribution);
    }

    [Test]
    public async Task Toggle_On_UntrustedAttribution_HtmlEscaped()
    {
        // SK chart-server entries default IsTrustedAttribution = false
        // because the credit line renders markup; a hostile provider's
        // "<img onerror=...>" would otherwise execute in the WASM origin. Pin
        // the escape so the tag renders as visible text.
        var (ctrl, js, _, _, _) = New();
        var chart = Chart("c1");
        chart.Attribution = "<img src=x onerror=alert(1)>";
        chart.IsTrustedAttribution = false;

        await ctrl.ToggleAsync(chart, true);

        await Assert.That(js.AttributionCalls[0]).DoesNotContain("<img");
        await Assert.That(js.AttributionCalls[0]).Contains("&lt;img");
    }

    [Test]
    [Arguments(null, null, 1, 18)]
    [Arguments(0, 0, 1, 18)]
    [Arguments(-5, -1, 1, 18)] // a negative minimum is no zoom
    [Arguments(2, 15, 2, 15)]
    [Arguments(2, 22, 2, 22)] // the map caps it anyway
    public async Task Toggle_On_ZoomsThatAreNone_GetTheDefaults(int? min, int? max, int expectedMin, int expectedMax)
    {
        var (ctrl, js, _, _, _) = New();
        var chart = Chart("c1");
        chart.MinZoom = min;
        chart.MaxZoom = max;

        await ctrl.ToggleAsync(chart, true);

        await Assert.That(js.MinZoomCalls[0]).IsEqualTo(expectedMin);
        await Assert.That(js.MaxZoomCalls[0]).IsEqualTo(expectedMax);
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
        var (ctrl, js, _, display, _) = New();
        display.ChartUpscaleEnabled = masterEnabled;
        display.ChartUpscaleLevels = configuredLevels;
        var chart = Chart("c1");
        chart.AllowUpscale = chartAllowUpscale;

        await ctrl.ToggleAsync(chart, true);

        await Assert.That(js.UpscaleLevelsCalls.Count).IsEqualTo(1);
        await Assert.That(js.UpscaleLevelsCalls[0]).IsEqualTo(expectedJsValue);
    }

    [Test]
    public async Task Toggle_On_Js_Failure_Toasts_Saves_The_Choice_And_Retries()
    {
        // A JS regression refuses the add. The helm's choice is saved at
        // once, the toast says what failed, and the reconciler tries again
        // after the first retry wait.
        var (ctrl, js, settings, _, errors) = New();
        js.NextAddError = new Microsoft.JSInterop.JSException("addLayer is undefined");

        var tap = ctrl.ToggleAsync(Chart("c1", "OpenSeaMap"), true);

        await Assert.That(errors.Select(e => e.name)).IsEquivalentTo(["OpenSeaMap"]);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["c1"]);
        await _time.AdvanceWhenArmedAsync(1, ChartLayerController.RetrySchedule[0]);
        await tap;
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["c1"]);
        await Assert.That(errors.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Quick_Bar_Untick_Tears_Down_Active_Chart()
    {
        // Helm un-ticks the chart in Layers panel -> rendering ALSO
        // goes off (so a removed chart doesn't ghost on the map).
        var (ctrl, js, _, _, _) = New();
        await ctrl.ToggleAsync(Chart("c1"), true);

        await ctrl.ToggleQuickBarAsync(Chart("c1"), false);

        await Assert.That(js.Removed).IsEquivalentTo(["c1"]);
        await Assert.That(ctrl.QuickBarCharts.Contains("c1")).IsFalse();
        await Assert.That(ctrl.EnabledCharts.Contains("c1")).IsFalse();
    }

    [Test]
    public async Task Quick_Bar_Tick_Activates_Inactive_Chart()
    {
        // Inverse: ticking the row in the panel = "I want this
        // chart". Activates rendering so the user doesn't have to
        // tap a separate quick-bar chip after.
        var (ctrl, js, _, _, _) = New();

        await ctrl.ToggleQuickBarAsync(Chart("c1"), true);

        await Assert.That(js.Added).IsEquivalentTo(["c1"]);
        await Assert.That(ctrl.QuickBarCharts.Contains("c1")).IsTrue();
    }

    [Test]
    public async Task Reorder_Up_Swaps_With_Previous()
    {
        // Three charts in order [a, b, c]; reorder b up (-1) yields
        // [b, a, c]. Pushed to JS so the z-stack matches.
        var (ctrl, js, settings, _, _) = New();
        await ctrl.ToggleAsync(Chart("a"), true);
        await ctrl.ToggleAsync(Chart("b"), true);
        await ctrl.ToggleAsync(Chart("c"), true);

        await ctrl.ReorderAsync(Chart("b"), -1);

        await Assert.That(settings.ChartOrder).IsEquivalentTo(["b", "a", "c"]);
        await Assert.That(js.OrderPushes[^1]).IsEquivalentTo(
            new[] { "b", "a", "c" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Reorder_Down_Swaps_With_Next()
    {
        var (ctrl, js, settings, _, _) = New();
        await ctrl.ToggleAsync(Chart("a"), true);
        await ctrl.ToggleAsync(Chart("b"), true);
        await ctrl.ToggleAsync(Chart("c"), true);

        await ctrl.ReorderAsync(Chart("a"), +1);

        await Assert.That(settings.ChartOrder).IsEquivalentTo(["b", "a", "c"]);
    }

    [Test]
    public async Task Reorder_At_Top_Edge_Is_No_Op()
    {
        var (ctrl, js, settings, _, _) = New();
        await ctrl.ToggleAsync(Chart("a"), true);
        await ctrl.ToggleAsync(Chart("b"), true);

        int pushesBefore = js.OrderPushes.Count;
        await ctrl.ReorderAsync(Chart("a"), -1);

        await Assert.That(js.OrderPushes.Count).IsEqualTo(pushesBefore);
        await Assert.That(settings.ChartOrder).IsEquivalentTo(["a", "b"]);
    }

    [Test]
    public async Task Reorder_Pads_Order_With_Missing_Enabled_Charts()
    {
        // Defensive: a stale ChartOrder list missing some currently-
        // enabled ids must NOT silently break the reorder. The
        // controller pads the list before the swap.
        var (ctrl, js, settings, _, _) = New();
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
        var (ctrl, js, settings, _, _) = New(saved);

        await ctrl.RestoreAsync(OfflineList());

        await Assert.That(js.Added).IsEquivalentTo(["osm"]);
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

        var (online, js, settings, _, _) = New(saved);
        await online.RestoreAsync(OnlineList("sk-bahamas"));

        await Assert.That(online.EnabledCharts).IsEquivalentTo(["osm", "openseamap", "sk-bahamas"]);
        await Assert.That(js.Added).IsEquivalentTo(["osm", "openseamap", "sk-bahamas"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm", "openseamap", "sk-bahamas"]);
    }

    [Test]
    public async Task Restore_With_The_Server_Back_Draws_The_Charts_It_Now_Lists()
    {
        // Same page, the server comes up: the page re-fetches the list
        // and restores again. Only the charts not drawn yet are added.
        var saved = new ChartFakeSettings(enabled: ["osm", "sk-bahamas", "sk-exumas"]);
        var (ctrl, js, settings, _, _) = New(saved);
        await ctrl.RestoreAsync(OfflineList());

        await ctrl.RestoreAsync(OnlineList("sk-bahamas", "sk-exumas", "sk-unused"));

        await Assert.That(js.Added).IsEquivalentTo(["osm", "sk-bahamas", "sk-exumas"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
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
        var (ctrl, js, settings, _, _) = New(saved);
        int orderChanged = 0;
        ctrl.OnChartOrderChanged = () => orderChanged++;

        await ctrl.RestoreAsync(ids.Select(id => Chart(id)).ToList());

        await Assert.That(js.Added).IsEquivalentTo(ids, TUnit.Assertions.Enums.CollectionOrdering.Matching);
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
        var (ctrl, js, settings, _, _) = New(saved);

        await ctrl.RestoreAsync([Chart("osm"), Chart("sk-bahamas")]);

        await Assert.That(js.Added).DoesNotContain("sk-bahamas");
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
        var (ctrl, js, settings, _, _) = New(saved);
        await ctrl.RestoreAsync(OfflineList());

        await ctrl.ToggleAsync(Chart("sk-bahamas"), false);
        await ctrl.RestoreAsync(OnlineList("sk-bahamas", "sk-exumas"));

        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm", "sk-exumas"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm", "sk-exumas"]);
        await Assert.That(js.Added).DoesNotContain("sk-bahamas");
    }

    [Test]
    public async Task Restore_Keeps_A_Saved_Chart_Whose_Layer_Failed_And_Retries()
    {
        // A JS failure on one chart doesn't drop the helm's choice: it
        // stays saved and is retried; the other chart is drawn at once.
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b"]);
        var (ctrl, js, settings, _, errors) = New(saved);
        js.NextAddError = new Microsoft.JSInterop.JSException("addLayer is undefined");

        var restore = ctrl.RestoreAsync([Chart("sk-a", "Alpha"), Chart("sk-b", "Bravo")]);

        await Assert.That(errors.Select(e => e.name)).IsEquivalentTo(["Alpha"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-b"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["sk-a", "sk-b"]);
        await _time.AdvanceWhenArmedAsync(1, ChartLayerController.RetrySchedule[0]);
        await restore;
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a", "sk-b"]);
    }

    [Test]
    public async Task Quick_Bar_Untick_Removes_A_Saved_Chart_That_Is_Not_Drawn()
    {
        // The chart's layer failed on restore and waits for its retry.
        // Unticking it in the Layers panel is an explicit off: the retry
        // finds nothing left to do.
        var saved = new ChartFakeSettings(enabled: ["sk-a"], quickBar: ["sk-a"]);
        var (ctrl, js, settings, _, _) = New(saved);
        js.NextAddError = new Microsoft.JSInterop.JSException("addLayer is undefined");
        var restore = ctrl.RestoreAsync([Chart("sk-a")]);

        var untick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), false);
        await _time.AdvanceWhenArmedAsync(1, ChartLayerController.RetrySchedule[0]);
        await Task.WhenAll(restore, untick);

        await Assert.That(js.Added).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEmpty();
        await Assert.That(settings.QuickBarChartIds).IsEmpty();
    }

    [Test]
    public async Task Disable_While_Its_Restore_Is_In_Flight_Wins()
    {
        // The helm taps a chart off while the restore is still adding
        // its layer: once the add returns, the layer comes off again.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, settings, _, _) = New(saved);
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;

        var restore = ctrl.RestoreAsync([Chart("sk-a")]);
        var off = ctrl.ToggleAsync(Chart("sk-a"), false);
        gate.SetResult();
        await Task.WhenAll(restore, off);

        await Assert.That(js.Removed).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEmpty();
    }

    [Test]
    public async Task Overlapping_Restores_Draw_A_Chart_Once()
    {
        // Two connect edges in quick succession can run two restores at
        // once; the chart is adopted into the order and quick bar once.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, settings, _, _) = New(saved);
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;

        var first = ctrl.RestoreAsync([Chart("sk-a")]);
        var second = ctrl.RestoreAsync([Chart("sk-a")]);
        gate.SetResult();
        await Task.WhenAll(first, second);

        await Assert.That(js.Added).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(settings.OrderWrites).IsEqualTo(1);
        await Assert.That(settings.QuickBarWrites).IsEqualTo(1);
        await Assert.That(settings.ChartOrder).IsEquivalentTo(["sk-a"]);
    }

    [Test]
    public async Task Tap_On_While_Its_Restore_Is_In_Flight_Adds_The_Layer_Once()
    {
        // The helm taps the chip of a saved chart the restore is still
        // adding: JS is asked once, and nothing is saved twice.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, settings, _, _) = New(saved);
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;

        var restore = ctrl.RestoreAsync([Chart("sk-a")]);
        var tap = ctrl.ToggleAsync(Chart("sk-a"), true);
        gate.SetResult();
        await Task.WhenAll(restore, tap);

        await Assert.That(js.Added).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(settings.EnabledWrites).IsEqualTo(0);
        await Assert.That(settings.OrderWrites).IsEqualTo(1);
        await Assert.That(settings.QuickBarWrites).IsEqualTo(1);
    }

    [Test]
    public async Task Restore_While_A_Tap_On_Is_In_Flight_Leaves_The_Chart_To_The_Tap()
    {
        // The helm switches a new chart on just as the server comes back:
        // the tap saves it once, the restore doesn't touch it.
        var (ctrl, js, settings, _, _) = New();
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;

        var tap = ctrl.ToggleAsync(Chart("sk-a"), true);
        var restore = ctrl.RestoreAsync([Chart("sk-a")]);
        gate.SetResult();
        await Task.WhenAll(tap, restore);

        await Assert.That(js.Added).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["sk-a"]);
        await Assert.That(settings.EnabledWrites).IsEqualTo(1);
        await Assert.That(settings.OrderWrites).IsEqualTo(1);
        await Assert.That(settings.QuickBarWrites).IsEqualTo(1);
    }

    [Test]
    public async Task Quick_Bar_Tick_During_A_Retry_Wait_Lets_The_Retry_Draw_It()
    {
        // The layer failed on restore; ticking the chart again in the
        // Layers panel joins the pending retry instead of a second add.
        // It is already saved, so the enabled set isn't rewritten.
        var saved = new ChartFakeSettings(enabled: ["sk-a"], quickBar: ["sk-a"], order: ["sk-a"]);
        var (ctrl, js, settings, _, _) = New(saved);
        js.NextAddError = new Microsoft.JSInterop.JSException("addLayer is undefined");
        var restore = ctrl.RestoreAsync([Chart("sk-a")]);

        var tick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), true);
        await _time.AdvanceWhenArmedAsync(1, ChartLayerController.RetrySchedule[0]);
        await Task.WhenAll(restore, tick);

        await Assert.That(js.Added).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(settings.EnabledWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Two_Phase_Restore_Reapplies_The_Saved_Draw_Order()
    {
        // Offline boot draws OSM; the server's chart, drawn later, lands
        // on top in JS. The helm's order keeps it under OSM, so the
        // restore pushes that order.
        var saved = new ChartFakeSettings(
            enabled: ["osm", "sk-bahamas"], order: ["sk-bahamas", "osm"]);
        var (ctrl, js, _, _, _) = New(saved);

        await ctrl.RestoreAsync(OfflineList());
        await ctrl.RestoreAsync(OnlineList("sk-bahamas"));

        await Assert.That(js.OrderPushes.Count).IsEqualTo(2);
        await Assert.That(js.OrderPushes[^1]).IsEquivalentTo(
            ["sk-bahamas", "osm"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Restore_That_Draws_Nothing_Pushes_No_Order()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-bahamas"], order: ["sk-bahamas"]);
        var (ctrl, js, _, _, _) = New(saved);

        await ctrl.RestoreAsync(OfflineList());

        await Assert.That(js.OrderPushes).IsEmpty();
    }

    /// <summary>Saved order a, b, c with a and c drawn: b sits in the
    /// middle of the stack the helm set up.</summary>
    private async Task<(ChartLayerController ctrl, FakeOverlaysJs js)> MidOrderRig()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-c"], order: ["sk-a", "sk-b", "sk-c"]);
        var (ctrl, js, _, _, _) = New(saved);
        await ctrl.RestoreAsync([Chart("sk-a"), Chart("sk-b"), Chart("sk-c")]);
        js.OrderPushes.Clear();
        return (ctrl, js);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Turning_On_A_Mid_Order_Chart_Pushes_The_Saved_Order(bool quickBar)
    {
        // JS stacks the new layer on top; the push puts b back under c.
        var (ctrl, js) = await MidOrderRig();

        if (quickBar) await ctrl.ToggleQuickBarAsync(Chart("sk-b"), true);
        else await ctrl.ToggleAsync(Chart("sk-b"), true);

        await Assert.That(js.OrderPushes.Count).IsEqualTo(1);
        await Assert.That(js.OrderPushes[0]).IsEquivalentTo(
            ["sk-a", "sk-b", "sk-c"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Enable_Batch_Pushes_The_Saved_Order_Once()
    {
        // First-run seeding: one push for the whole batch.
        var (ctrl, js, _, _, _) = New();

        await ctrl.EnableAsync(OfflineList());

        await Assert.That(js.OrderPushes.Count).IsEqualTo(1);
        await Assert.That(js.OrderPushes[0]).IsEquivalentTo(
            BuiltInIds, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Enable_That_Draws_Nothing_Pushes_No_Order()
    {
        // A chart without tiles can't be drawn, a chart JS keeps refusing
        // isn't drawn, and an off of a chart that isn't drawn changes no
        // layer: none of them pushes the order.
        var (ctrl, js) = await MidOrderRig();
        var noTiles = Chart("sk-d");
        noTiles.TilemapUrl = null;
        js.FailAdds = int.MaxValue;

        await ctrl.EnableAsync([noTiles]);
        await DriveAsync(ctrl.ToggleAsync(Chart("sk-b"), true));
        await ctrl.ToggleAsync(Chart("sk-e"), false);

        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a", "sk-c"]);
        await Assert.That(js.OrderPushes).IsEmpty();
    }

    [Test]
    public async Task An_Order_Slot_Saved_After_The_Add_Answered_Is_Still_Pushed()
    {
        // Storage answers slower than JS: the new chart's layer is in and
        // its loop has pushed the order before its order slot is saved.
        // Once it is, the order is pushed again with the new chart, so it
        // isn't left under the stack.
        var saved = new ChartFakeSettings(enabled: ["sk-b", "sk-c"], quickBar: ["sk-b", "sk-c"], order: ["sk-b", "sk-c"]);
        var (ctrl, js, settings, _, _) = New(saved);
        await ctrl.RestoreAsync([Chart("sk-b"), Chart("sk-c"), Chart("sk-d")]);
        js.OrderPushes.Clear();
        var add = new TaskCompletionSource();
        js.AddGates["sk-d"] = add;
        var write = new TaskCompletionSource();
        settings.NextEnabledWriteGate = write;

        var tap = ctrl.ToggleAsync(Chart("sk-d"), true);
        add.SetResult();
        await Task.Yield();
        write.SetResult();
        await tap;

        await Assert.That(js.OrderPushes[^1]).IsEquivalentTo(
            ["sk-b", "sk-c", "sk-d"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Restore_Order_Push_Failure_Toasts()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, errors) = New(saved);
        js.NextOrderError = new Microsoft.JSInterop.JSException("setZIndex is undefined");

        await ctrl.RestoreAsync([Chart("sk-a")]);
        FlushToasts();

        await Assert.That(errors.Select(e => e.name)).IsEquivalentTo(["stack"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
    }

    [Test]
    public async Task A_Refused_Order_Push_Is_Retried_Once_After_The_First_Wait()
    {
        // JS refuses the restore's push: one retry after the first retry
        // wait gets the order to JS.
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b"], order: ["sk-b", "sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        js.FailOrderPushes = 1;

        await ctrl.RestoreAsync([Chart("sk-a"), Chart("sk-b")]);
        await Assert.That(js.OrderPushes).IsEmpty();
        await _time.AdvanceWhenArmedAsync(1, ChartLayerController.RetrySchedule[0]);

        await Assert.That(js.OrderPushes.Count).IsEqualTo(1);
        await Assert.That(js.OrderPushes[0]).IsEquivalentTo(
            ["sk-b", "sk-a"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Order_Push_Refusals_Retry_Once_And_Toast_Once_Per_Run()
    {
        // JS keeps refusing: one toast, one retry, and nothing more until
        // something new asks for a push. After a push is taken, the next
        // refusal toasts again.
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b"], order: ["sk-a", "sk-b"]);
        var (ctrl, js, _, _, errors) = New(saved);
        js.FailOrderPushes = int.MaxValue;

        await ctrl.RestoreAsync([Chart("sk-a"), Chart("sk-b")]);
        await _time.AdvanceWhenArmedAsync(1, ChartLayerController.RetrySchedule[0]);
        _time.Advance(TimeSpan.FromMinutes(1));
        FlushToasts();

        await Assert.That(js.OrderPushAttempts).IsEqualTo(2);
        await Assert.That(errors.Select(e => e.name)).IsEquivalentTo(["stack"]);

        js.FailOrderPushes = 0;
        await ctrl.ReorderAsync(Chart("sk-b"), -1);
        js.FailOrderPushes = 1;
        await ctrl.ReorderAsync(Chart("sk-b"), +1);
        FlushToasts();

        await Assert.That(errors.Count(e => e.name == "stack")).IsEqualTo(2);
    }

    [Test]
    public async Task The_Order_Push_Retry_Stops_When_The_Page_Goes()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        js.FailOrderPushes = 1;
        await ctrl.RestoreAsync([Chart("sk-a")]);

        ctrl.MarkDisposed();
        _time.Advance(TimeSpan.FromMinutes(1));

        await Assert.That(js.OrderPushAttempts).IsEqualTo(1);
    }

    [Test]
    public async Task An_Order_Push_Already_In_Flight_Is_Not_Sent_Again()
    {
        // The restore's push is still out when a tap on the same, already
        // drawn chart settles: the stack is the same, so JS is asked once.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        js.NextOrderGate = new TaskCompletionSource();
        var gate = js.NextOrderGate;

        var restore = ctrl.RestoreAsync([Chart("sk-a")]);
        await ctrl.ToggleAsync(Chart("sk-a"), true);
        gate.SetResult();
        await restore;

        await Assert.That(js.OrderPushAttempts).IsEqualTo(1);
    }

    [Test]
    public async Task A_Rebuild_Never_Shows_The_Chart_As_Off()
    {
        // The server changes a drawn chart's tiles: its layer is removed
        // and added again. The chip reads EnabledCharts, so it must stay
        // on throughout, and no change is announced (nothing changed for
        // the helm).
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v1/{z}/{x}/{y}")]);
        var seen = new List<bool>();
        ctrl.OnDrawnChanged = () => seen.Add(ctrl.EnabledCharts.Contains("sk-a"));
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;

        var restore = ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v2/{z}/{x}/{y}")]);
        await Assert.That(js.Removed).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        gate.SetResult();
        await restore;

        await Assert.That(seen).IsEmpty();
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
    }

    [Test]
    public async Task A_Rebuild_Whose_Add_Fails_For_Good_Announces_The_Chart_Off()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v1/{z}/{x}/{y}")]);
        var seen = new List<bool>();
        ctrl.OnDrawnChanged = () => seen.Add(ctrl.EnabledCharts.Contains("sk-a"));
        js.FailAdds = int.MaxValue;

        await DriveAsync(ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v2/{z}/{x}/{y}")]));

        await Assert.That(seen).IsEquivalentTo([false]);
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
        // The helm leaves the chart while a restore is adding a layer: the
        // JS wrapper answers silently by then. The loop stops without an
        // order push, and calls made afterwards write nothing.
        var saved = new ChartFakeSettings(enabled: ["sk-a"], quickBar: ["sk-a"], order: ["sk-a"]);
        var (ctrl, js, settings, _, _) = New(saved);
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;

        var restore = ctrl.RestoreAsync([Chart("sk-a")]);
        ctrl.MarkDisposed();
        gate.SetResult();
        await restore;
        await ctrl.ToggleQuickBarAsync(Chart("sk-c"), true);
        await ctrl.ToggleAsync(Chart("sk-a"), false);
        await ctrl.SeedDefaultsOnceAsync(OfflineList());
        await ctrl.ReorderAsync(Chart("sk-a"), +1);

        await Assert.That(settings.EnabledWrites).IsEqualTo(0);
        await Assert.That(settings.OrderWrites).IsEqualTo(0);
        await Assert.That(settings.QuickBarWrites).IsEqualTo(0);
        await Assert.That(settings.MarkSeededCalls).IsEqualTo(0);
        await Assert.That(js.OrderPushes.Count).IsEqualTo(0);
        await Assert.That(js.Added).IsEquivalentTo(["sk-a"]);
    }

    [Test]
    public async Task Enable_Many_Saves_Each_Setting_Once()
    {
        // First-run seeding switches the built-in pair on in one batch.
        var (ctrl, js, settings, _, _) = New();
        int orderChanged = 0;
        ctrl.OnChartOrderChanged = () => orderChanged++;

        await ctrl.EnableAsync(OfflineList());

        await Assert.That(js.Added).IsEquivalentTo(BuiltInIds, TUnit.Assertions.Enums.CollectionOrdering.Matching);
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
    public async Task A_Layer_That_Keeps_Failing_Is_Given_Up_Loudly()
    {
        // JS refuses every try: one toast at the first failure, one when
        // the schedule runs out (with what the helm can do), and the chart
        // stays saved (the next tap or list change tries again). Nothing
        // was drawn, so no order is pushed.
        var (ctrl, js, settings, _, errors) = New();
        js.FailAdds = int.MaxValue;

        var tap = ctrl.ToggleAsync(Chart("sk-a", "Alpha"), true);
        for (int i = 0; i < ChartLayerController.RetrySchedule.Count; i++)
            await _time.AdvanceWhenArmedAsync(i + 1, ChartLayerController.RetrySchedule[i]);
        await tap;
        FlushToasts();

        await Assert.That(errors.Select(e => e.msg)).IsEquivalentTo(
            [
                "could not enable (addLayer is undefined)",
                "still could not enable after 4 tries (addLayer is undefined); tap the chip to try again, or untick it in Layers to stop",
            ],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["sk-a"]);
        await Assert.That(js.AddAttempts).IsEqualTo(4);
        await Assert.That(js.OrderPushes).IsEmpty();
        await Assert.That(ctrl.GaveUp).IsEquivalentTo(["sk-a"]);
    }

    [Test]
    public async Task A_Burst_Of_Refusals_Is_One_Toast_Per_Message()
    {
        // A JS regression refuses every add: three charts restored give
        // one "could not enable" toast naming all three, and one give-up
        // toast later, not six.
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b", "sk-c"]);
        var (ctrl, js, _, _, errors) = New(saved);
        js.FailAdds = int.MaxValue;

        var restore = ctrl.RestoreAsync([Chart("sk-a", "Alpha"), Chart("sk-b", "Bravo"), Chart("sk-c", "Charlie")]);
        await Assert.That(errors).IsEquivalentTo([("Alpha, Bravo and Charlie", "could not enable (addLayer is undefined)")]);
        await DriveAsync(restore);
        FlushToasts();

        await Assert.That(errors.Count).IsEqualTo(2);
        await Assert.That(errors[1].name).IsEqualTo("Alpha, Bravo and Charlie");
        await Assert.That(errors[1].msg).StartsWith("still could not enable after 4 tries");
    }

    [Test]
    public async Task A_Retry_For_A_New_Descriptor_Starts_A_Fresh_Schedule()
    {
        // v1 is refused twice; the list brings v2 during the second wait.
        // Its failures count from zero, so two more refusals don't make
        // it give up, and the fifth try draws v2.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, errors) = New(saved);
        js.FailAdds = 4;

        var first = ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v1/{z}/{x}/{y}")]);
        await _time.AdvanceWhenArmedAsync(1, ChartLayerController.RetrySchedule[0]);
        await _time.WaitForTimersCreatedAsync(2);
        var second = ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v2/{z}/{x}/{y}")]);
        await DriveAsync(Task.WhenAll(first, second));
        FlushToasts();

        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(js.TileUrlCalls).IsEquivalentTo(["http://pi/v2/{z}/{x}/{y}"]);
        await Assert.That(errors.Exists(e => e.msg.StartsWith("still could not"))).IsFalse();
    }

    [Test]
    public async Task Disable_Of_An_Undrawn_Unsaved_Chart_Does_Nothing()
    {
        // Nothing on the map and nothing saved: no JS call, no write.
        var (ctrl, js, settings, _, _) = New();

        await ctrl.ToggleAsync(Chart("sk-a"), false);

        await Assert.That(js.Removed).IsEmpty();
        await Assert.That(settings.EnabledWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Tick_Then_Untick_Within_One_Round_Trip_Leaves_The_Chart_Off()
    {
        // The helm ticks a chart in the Layers panel and unticks it
        // before JS answered the add: the layer comes off once the add
        // returns, and it is neither saved nor kept in the quick bar.
        var (ctrl, js, settings, _, _) = New();
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;

        var tick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), true);
        var untick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), false);
        gate.SetResult();
        await Task.WhenAll(tick, untick);

        await Assert.That(js.Added).IsEquivalentTo(["sk-a"]);
        await Assert.That(js.Removed).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(ctrl.QuickBarCharts).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEmpty();
        await Assert.That(settings.QuickBarChartIds).IsEmpty();
    }

    [Test]
    public async Task Untick_Then_Tick_Within_One_Round_Trip_Leaves_The_Chart_On()
    {
        // The other order: an untick still removing the layer, then a
        // tick. The tick wins: the layer goes back on and stays saved.
        var saved = new ChartFakeSettings(enabled: ["sk-a"], quickBar: ["sk-a"], order: ["sk-a"]);
        var (ctrl, js, settings, _, _) = New(saved);
        await ctrl.RestoreAsync([Chart("sk-a")]);
        var gate = new TaskCompletionSource();
        js.RemoveGates["sk-a"] = gate;

        var untick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), false);
        var tick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), true);
        gate.SetResult();
        await Task.WhenAll(untick, tick);

        await Assert.That(js.Added).IsEquivalentTo(["sk-a", "sk-a"]);
        await Assert.That(js.Removed).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["sk-a"]);
        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(["sk-a"]);
        // The restore's push, then one after the re-add put the layer on
        // top again.
        await Assert.That(js.OrderPushes.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Untick_During_The_Ticks_Order_Push_Stays_Off()
    {
        // The add has answered and the tick is pushing the draw order
        // when the helm unticks. The untick takes the layer down, and the
        // tick's save must not bring the chart back on the next reload.
        var (ctrl, js, settings, _, _) = New();
        js.NextOrderGate = new TaskCompletionSource();
        var gate = js.NextOrderGate;

        var tick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), true);
        await ctrl.ToggleQuickBarAsync(Chart("sk-a"), false);
        gate.SetResult();
        await tick;

        await Assert.That(js.Removed).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEmpty();
        await Assert.That(settings.QuickBarChartIds).IsEmpty();
    }

    [Test]
    public async Task Off_During_A_Seeding_Batchs_Order_Push_Stays_Off()
    {
        // First-run seeding draws both built-ins; the helm switches OSM
        // off before the batch has saved. Only OpenSeaMap is saved.
        var (ctrl, js, settings, _, _) = New();
        js.NextOrderGate = new TaskCompletionSource();
        var gate = js.NextOrderGate;

        var seeding = ctrl.EnableAsync(OfflineList());
        await ctrl.ToggleAsync(BuiltInCharts.All[0], false);
        gate.SetResult();
        await seeding;

        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo([BuiltInCharts.OpenSeaMapIdentifier]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo([BuiltInCharts.OpenSeaMapIdentifier]);
    }

    [Test]
    public async Task Add_Failing_After_An_Untick_Is_Not_Toasted()
    {
        // The helm unticks while the add is out, and then JS rejects the
        // add: the layer is off, as asked, so there is nothing to report
        // or retry.
        var (ctrl, js, settings, _, errors) = New();
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;

        var tick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), true);
        var untick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), false);
        gate.SetException(new Microsoft.JSInterop.JSException("addLayer is undefined"));
        await Task.WhenAll(tick, untick);

        await Assert.That(errors).IsEmpty();
        await Assert.That(_time.TimersCreated).IsEqualTo(0);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEmpty();
    }

    [Test]
    public async Task Remove_Failing_While_Still_Wanted_Off_Is_Toasted()
    {
        // The counterpart: the helm still wants the chart off when JS
        // rejects the remove, so the toast stays.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, errors) = New(saved);
        await ctrl.RestoreAsync([Chart("sk-a", "Alpha")]);
        js.NextRemoveError = new Microsoft.JSInterop.JSException("removeLayer is undefined");

        var off = ctrl.ToggleAsync(Chart("sk-a", "Alpha"), false);
        await _time.AdvanceWhenArmedAsync(1, ChartLayerController.RetrySchedule[0]);
        await off;

        await Assert.That(errors.Select(e => e.msg)).IsEquivalentTo(["could not disable (removeLayer is undefined)"]);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
    }

    [Test]
    public async Task Chip_Off_On_Off_Within_One_Round_Trip_Ends_Off()
    {
        // Three taps on a restoring chart before JS answers: the last
        // one counts, and JS is asked to add once and remove once.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, settings, _, _) = New(saved);
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;

        var restore = ctrl.RestoreAsync([Chart("sk-a")]);
        var taps = new[]
        {
            ctrl.ToggleAsync(Chart("sk-a"), false),
            ctrl.ToggleAsync(Chart("sk-a"), true),
            ctrl.ToggleAsync(Chart("sk-a"), false),
        };
        gate.SetResult();
        await Task.WhenAll([restore, .. taps]);

        await Assert.That(js.Added).IsEquivalentTo(["sk-a"]);
        await Assert.That(js.Removed).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEmpty();
    }

    [Test]
    public async Task Disable_Js_Failure_Saves_The_Off_And_Retries_The_Remove()
    {
        // JS refuses the remove: the toast says why and the layer stays
        // for now (its chip still shows it), but the off is the helm's
        // choice and is saved, and the remove is retried.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, settings, _, errors) = New(saved);
        await ctrl.RestoreAsync([Chart("sk-a", "Alpha")]);
        js.NextRemoveError = new Microsoft.JSInterop.JSException("removeLayer is undefined");

        var off = ctrl.ToggleAsync(Chart("sk-a", "Alpha"), false);

        await Assert.That(errors.Select(e => e.name)).IsEquivalentTo(["Alpha"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(settings.EnabledChartIds).IsEmpty();
        await _time.AdvanceWhenArmedAsync(1, ChartLayerController.RetrySchedule[0]);
        await off;
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
    }

    [Test]
    public async Task Untick_With_A_Js_Failure_Keeps_The_Untick()
    {
        // Same refusal from the Layers panel: the quick bar the helm just
        // took the chart out of stays without it, before and after the
        // retry.
        var saved = new ChartFakeSettings(enabled: ["sk-a"], quickBar: ["sk-a"], order: ["sk-a"]);
        var (ctrl, js, settings, _, _) = New(saved);
        await ctrl.RestoreAsync([Chart("sk-a")]);
        js.NextRemoveError = new Microsoft.JSInterop.JSException("removeLayer is undefined");

        var untick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), false);
        await Assert.That(settings.QuickBarChartIds).IsEmpty();
        await _time.AdvanceWhenArmedAsync(1, ChartLayerController.RetrySchedule[0]);
        await untick;

        await Assert.That(ctrl.QuickBarCharts).IsEmpty();
        await Assert.That(settings.QuickBarChartIds).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEmpty();
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
    }

    [Test]
    public async Task Untick_While_The_Restore_Adds_Another_Chart_Keeps_The_Untick()
    {
        // The restore drew A and is still adding B when the helm unticks
        // A. Nothing brings A back into the quick bar or the saved set.
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b"]);
        var (ctrl, js, settings, _, _) = New(saved);
        var gate = new TaskCompletionSource();
        js.AddGates["sk-b"] = gate;

        var restore = ctrl.RestoreAsync([Chart("sk-a"), Chart("sk-b")]);
        await ctrl.ToggleQuickBarAsync(Chart("sk-a"), false);
        gate.SetResult();
        await restore;

        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(["sk-b"]);
        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(["sk-b"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["sk-b"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-b"]);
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
        var (ctrl, js, settings, _, _) = New(saved);
        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v1/{z}/{x}/{y}"), BuiltInCharts.All[0]]);
        js.OrderPushes.Clear();

        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v2/{z}/{x}/{y}"), BuiltInCharts.All[0]]);

        await Assert.That(js.Removed).IsEquivalentTo(["sk-a"]);
        await Assert.That(js.TileUrlCalls[^1]).IsEqualTo("http://pi/v2/{z}/{x}/{y}");
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a", "osm"]);
        await Assert.That(js.OrderPushes.Count).IsEqualTo(1);
        await Assert.That(js.OrderPushes[0]).IsEquivalentTo(
            ["sk-a", "osm"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(settings.EnabledWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Restore_Leaves_An_Unchanged_Drawn_Chart_Alone()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v1/{z}/{x}/{y}")]);
        js.OrderPushes.Clear();

        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v1/{z}/{x}/{y}")]);

        await Assert.That(js.Added.Count).IsEqualTo(1);
        await Assert.That(js.Removed).IsEmpty();
        await Assert.That(js.OrderPushes).IsEmpty();
    }

    [Test]
    public async Task Off_During_A_Rebuild_Ends_Off()
    {
        // The helm switches the chart off while its new layer is being
        // added: it ends off and unsaved.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, settings, _, _) = New(saved);
        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v1/{z}/{x}/{y}")]);
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;

        var restore = ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v2/{z}/{x}/{y}")]);
        var off = ctrl.ToggleAsync(ChartAt("sk-a", "http://pi/v2/{z}/{x}/{y}"), false);
        gate.SetResult();
        await Task.WhenAll(restore, off);

        await Assert.That(js.Removed).IsEquivalentTo(["sk-a", "sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEmpty();
    }

    [Test]
    public async Task A_Failed_Rebuild_Toasts_And_Finishes_On_The_Retry()
    {
        // The remove of the old layer is refused: the old layer stays
        // meanwhile, the toast says the update failed, and the retry
        // finishes the rebuild from the new descriptor.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, errors) = New(saved);
        await ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v1/{z}/{x}/{y}")]);
        js.NextRemoveError = new Microsoft.JSInterop.JSException("removeLayer is undefined");

        var restore = ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v2/{z}/{x}/{y}")]);

        await Assert.That(errors.Select(e => e.msg)).IsEquivalentTo(["could not update (removeLayer is undefined)"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await _time.AdvanceWhenArmedAsync(1, ChartLayerController.RetrySchedule[0]);
        await restore;
        await Assert.That(js.TileUrlCalls).IsEquivalentTo(
            ["http://pi/v1/{z}/{x}/{y}", "http://pi/v2/{z}/{x}/{y}"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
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
        var (ctrl, js, settings, _, _) = New(saved);

        await ctrl.SeedDefaultsOnceAsync(OfflineList());

        await Assert.That(js.Added).IsEmpty();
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
        // are drawn at once (JS answers synchronously, inside the seed's
        // batch), and their order slots are saved after. The order must
        // still reach JS, or every seeded layer sits at the same z.
        var (ctrl, js, settings, _, _) = New();
        List<SignalkChart> listed = [.. BuiltInCharts.All, Chart("sk-sea", "Bahamas Sea Map")];
        await ctrl.RestoreAsync(listed);

        await ctrl.SeedDefaultsOnceAsync(listed);
        await ctrl.WhenIdleAsync();

        await Assert.That(js.OrderPushes[^1]).IsEquivalentTo(
            settings.ChartOrder, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(js.OrderPushes[^1]).Contains("sk-sea");
    }

    [Test]
    public async Task Seeding_With_Slow_Storage_Pushes_The_Saved_Order()
    {
        // The same with storage answering after the layers are in: the
        // order slots land once every loop has finished.
        var (ctrl, js, settings, _, _) = New();
        List<SignalkChart> listed = [.. BuiltInCharts.All, Chart("sk-sea", "Bahamas Sea Map")];
        await ctrl.RestoreAsync(listed);
        var write = new TaskCompletionSource();
        settings.NextEnabledWriteGate = write;

        var seeding = ctrl.SeedDefaultsOnceAsync(listed);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm", "openseamap", "sk-sea"]);
        write.SetResult();
        await seeding;
        await ctrl.WhenIdleAsync();

        await Assert.That(js.OrderPushes[^1]).IsEquivalentTo(
            ["osm", "openseamap", "sk-sea"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Seeded_Layer_Landing_Later_Tells_The_Page()
    {
        // The seed returns before its add answers (the Map page's
        // bootstrap goes on); when the layer lands, the page must hear of
        // it to light the chip, with no other input to re-render it.
        var (ctrl, js, _, _, _) = New();
        var gate = new TaskCompletionSource();
        js.AddGates[BuiltInCharts.OsmIdentifier] = gate;
        int changes = 0;
        ctrl.OnDrawnChanged = () => changes++;
        await ctrl.SeedDefaultsOnceAsync(OfflineList());
        int beforeTheAnswer = changes;

        gate.SetResult();
        await ctrl.WhenIdleAsync();

        await Assert.That(beforeTheAnswer).IsEqualTo(1);   // OpenSeaMap, answered at once
        await Assert.That(changes).IsEqualTo(2);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(BuiltInIds);
    }

    [Test]
    public async Task No_Drawn_Change_Is_Raised_Once_The_Page_Is_Gone()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;
        int changes = 0;
        ctrl.OnDrawnChanged = () => changes++;
        var restore = ctrl.RestoreAsync([Chart("sk-a")]);

        ctrl.MarkDisposed();
        gate.SetResult();
        await restore;

        await Assert.That(changes).IsEqualTo(0);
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
    public async Task A_Refused_Order_Push_Is_Retried_On_The_Next_Save()
    {
        // Saved order a, b, x, c with a, b and c drawn. Moving b up is
        // refused by JS, so the map keeps a, b, c. Moving a down across x
        // leaves the drawn charts ranked b, a, c, which is what the refused
        // push asked for; it must still reach JS.
        var saved = new ChartFakeSettings(
            enabled: ["sk-a", "sk-b", "sk-c"], order: ["sk-a", "sk-b", "sk-x", "sk-c"]);
        var (ctrl, js, _, _, errors) = New(saved);
        await ctrl.RestoreAsync([Chart("sk-a"), Chart("sk-b"), Chart("sk-x"), Chart("sk-c")]);
        js.OrderPushes.Clear();
        js.NextOrderError = new Microsoft.JSInterop.JSException("setZIndex is undefined");

        await ctrl.ReorderAsync(Chart("sk-b"), -1);
        await ctrl.ReorderAsync(Chart("sk-a"), +1);
        FlushToasts();

        await Assert.That(errors.Select(e => e.name)).IsEquivalentTo(["stack"]);
        await Assert.That(js.OrderPushes.Count).IsEqualTo(1);
        await Assert.That(js.OrderPushes[0]).IsEquivalentTo(
            ["sk-b", "sk-x", "sk-a", "sk-c"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Seeding_Returns_Without_Waiting_For_Refused_Layers()
    {
        // The Map page awaits the seed in its bootstrap: a refused add,
        // which retries for up to 14 s, must not hold that up.
        var (ctrl, js, settings, _, _) = New();
        js.FailAdds = int.MaxValue;

        var seeding = ctrl.SeedDefaultsOnceAsync(OfflineList());

        await Assert.That(seeding.IsCompleted).IsTrue();
        await Assert.That(settings.MarkSeededCalls).IsEqualTo(1);
        ctrl.MarkDisposed();
    }

    [Test]
    public async Task Seeding_Is_Done_Once_Its_Choice_Is_Saved_Even_If_Layers_Fail()
    {
        // The defaults are saved and the seeding is marked done before the
        // layers are drawn: a layer JS refuses is retried, and redrawn on
        // every later visit from the saved choice.
        var (ctrl, js, settings, _, _) = New();
        js.FailAdds = int.MaxValue;

        var seeding = ctrl.SeedDefaultsOnceAsync(OfflineList());

        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(BuiltInIds);
        await Assert.That(settings.MarkSeededCalls).IsEqualTo(1);
        ctrl.MarkDisposed();
        await seeding;
    }

    [Test]
    public async Task Restore_Skips_A_Chart_Without_A_Tile_Url()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, settings, _, _) = New(saved);
        var chart = Chart("sk-a");
        chart.TilemapUrl = null;

        await ctrl.RestoreAsync([chart]);

        await Assert.That(js.Added).IsEmpty();
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["sk-a"]);
    }

    // --- Reconciler: desired state wins over every interleaving ---

    [Test]
    public async Task A_Server_Chart_Claiming_A_Built_In_Id_Never_Takes_Over_Its_Layer()
    {
        // A chart source publishes its own "osm". The helm's saved OSM is
        // the built-in, and stays the built-in, whatever the list says.
        var saved = new ChartFakeSettings(enabled: ["osm"]);
        var (ctrl, js, _, _, _) = New(saved);
        var impostor = ChartAt(BuiltInCharts.OsmIdentifier, "http://elsewhere/{z}/{x}/{y}");
        string builtInUrl = BuiltInCharts.All[0].GetTileUrl()!;

        await ctrl.RestoreAsync([.. BuiltInCharts.All, impostor]);
        await ctrl.RestoreAsync([impostor]);

        await Assert.That(js.TileUrlCalls).IsEquivalentTo([builtInUrl]);
        await Assert.That(js.Removed).IsEmpty();
    }

    [Test]
    public async Task A_Drawn_Chart_A_Later_List_Drops_Comes_Off_And_Stays_Saved()
    {
        // The server stops listing a drawn chart: its layer comes off (no
        // layer without a Layers row and chip), the choice stays saved,
        // and the chart is drawn again once a list carries it.
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b"]);
        var (ctrl, js, settings, _, _) = New(saved);
        await ctrl.RestoreAsync(OnlineList("sk-a", "sk-b"));

        await ctrl.RestoreAsync(OnlineList("sk-b"));
        await Assert.That(js.Removed).IsEquivalentTo(["sk-a"]);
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
    public async Task A_Newer_Descriptor_During_An_Add_Is_Applied_After_It()
    {
        // The catalog brings v2 while the v1 add is still out: once it
        // returns, the layer is rebuilt from v2.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;

        var first = ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v1/{z}/{x}/{y}")]);
        js.AddGates.Clear();
        var second = ctrl.RestoreAsync([ChartAt("sk-a", "http://pi/v2/{z}/{x}/{y}")]);
        gate.SetResult();
        await Task.WhenAll(first, second);

        await Assert.That(js.TileUrlCalls).IsEquivalentTo(
            ["http://pi/v1/{z}/{x}/{y}", "http://pi/v2/{z}/{x}/{y}"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(js.Removed).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
    }

    [Test]
    public async Task An_Untick_Whose_Remove_Fails_Is_Never_Undone()
    {
        // Tick, untick while the add is out, then JS refuses the remove
        // that takes the late layer down. The chart's chip and saved
        // choice stay gone; the remove is retried.
        var (ctrl, js, settings, _, _) = New();
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;

        var tick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), true);
        var untick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), false);
        js.NextRemoveError = new Microsoft.JSInterop.JSException("removeLayer is undefined");
        gate.SetResult();

        await Assert.That(settings.QuickBarChartIds).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEmpty();
        await _time.AdvanceWhenArmedAsync(1, ChartLayerController.RetrySchedule[0]);
        await Task.WhenAll(tick, untick);

        await Assert.That(ctrl.QuickBarCharts).IsEmpty();
        await Assert.That(settings.QuickBarChartIds).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEmpty();
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
    }

    [Test]
    public async Task An_Untick_With_Its_Remove_Pending_Stays_Through_The_Batch()
    {
        // The restore drew A and waits for B; the helm unticks A and its
        // remove is still out when B arrives. A's chip doesn't come back.
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b"], quickBar: ["sk-a", "sk-b"]);
        var (ctrl, js, settings, _, _) = New(saved);
        var addB = new TaskCompletionSource();
        js.AddGates["sk-b"] = addB;
        var removeA = new TaskCompletionSource();
        js.RemoveGates["sk-a"] = removeA;

        var restore = ctrl.RestoreAsync([Chart("sk-a"), Chart("sk-b")]);
        var untick = ctrl.ToggleQuickBarAsync(Chart("sk-a"), false);
        addB.SetResult();
        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(["sk-b"]);
        removeA.SetResult();
        await Task.WhenAll(restore, untick);

        await Assert.That(ctrl.QuickBarCharts).IsEquivalentTo(["sk-b"]);
        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(["sk-b"]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-b"]);
    }

    [Test]
    public async Task Offs_During_The_Seed_Keep_It_Done()
    {
        // The helm switches both defaults off before their layers are
        // in: that is a choice, so the seed stays done and nothing is
        // saved on.
        var (ctrl, js, settings, _, _) = New();
        var gate = new TaskCompletionSource();
        js.AddGates[BuiltInCharts.OsmIdentifier] = gate;

        var seeding = ctrl.SeedDefaultsOnceAsync(OfflineList());
        var offs = OfflineList().Select(c => ctrl.ToggleAsync(c, false)).ToList();
        gate.SetResult();
        await Task.WhenAll([seeding, .. offs]);

        await Assert.That(settings.MarkSeededCalls).IsEqualTo(1);
        await Assert.That(settings.EnabledChartIds).IsEmpty();
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
    }

    // --- Format gate: only charts Ona can draw reach JS ---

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
        // The helm taps a pbf chart: one clear toast, no JS call, nothing
        // saved, so the chart is never "on" but blank.
        var (ctrl, js, settings, _, errors) = New();

        await ctrl.ToggleAsync(VectorChart("v1"), true);

        await Assert.That(errors).IsEquivalentTo([("Vector v1", "vector charts are not supported yet")]);
        await Assert.That(js.AddAttempts).IsEqualTo(0);
        await Assert.That(js.OrderPushAttempts).IsEqualTo(0);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(ctrl.QuickBarCharts).IsEmpty();
        await Assert.That(settings.EnabledWrites + settings.QuickBarWrites + settings.OrderWrites).IsEqualTo(0);
        await Assert.That(ctrl.SavedNotDrawn).IsEmpty();
    }

    [Test]
    public async Task Toggle_On_Unsupported_Type_Is_Refused()
    {
        var (ctrl, js, settings, _, errors) = New();
        var wms = Chart("w1");
        wms.Type = "WMS";

        await ctrl.ToggleAsync(wms, true);

        await Assert.That(errors).IsEquivalentTo([("Chart", "this chart format is not supported")]);
        await Assert.That(js.AddAttempts).IsEqualTo(0);
        await Assert.That(settings.EnabledChartIds).IsEmpty();
    }

    [Test]
    public async Task Enable_Refuses_Only_The_Charts_Ona_Cannot_Draw()
    {
        // One call with two vector charts and a raster one: the raster one
        // is drawn, the other two share one toast.
        var (ctrl, js, settings, _, errors) = New();

        await ctrl.EnableAsync([VectorChart("v1"), Chart("r1"), VectorChart("v2")]);

        await Assert.That(errors).IsEquivalentTo([("Vector v1 and Vector v2", "vector charts are not supported yet")]);
        await Assert.That(js.Added).IsEquivalentTo(["r1"]);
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
        var (ctrl, js, settings, _, errors) = New();
        int versionBefore = ctrl.QuickBarVersion;

        await ctrl.ToggleQuickBarAsync(VectorChart("v1"), true);

        await Assert.That(errors.Count).IsEqualTo(1);
        await Assert.That(js.AddAttempts).IsEqualTo(0);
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
        var (ctrl, js, settings, _, errors) = New(saved);

        await ctrl.RestoreAsync([VectorChart("v1"), Chart("r1")]);

        await Assert.That(errors).IsEmpty();
        await Assert.That(_infos).IsEmpty();
        await Assert.That(js.Added).IsEquivalentTo(["r1"]);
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
        var (ctrl, js, settings, _, errors) = New(saved);
        var refused = Chart("c1");
        refused.Type = "WMS";
        await ctrl.RestoreAsync([refused, Chart("r1")]);
        await Assert.That(js.Added).IsEmpty();

        await ctrl.RestoreAsync([Chart("c1"), Chart("r1")]);

        await Assert.That(errors).IsEmpty();
        await Assert.That(js.Added).IsEquivalentTo(["c1"]);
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
        var (ctrl, js, settings, _, errors) = New();
        var chart = new SignalkChart { Identifier = "c", Name = "C", TilemapUrl = url, Type = type, Format = format };

        await ctrl.ToggleAsync(chart, true);

        await Assert.That(errors).IsEmpty();
        await Assert.That(js.Added).IsEquivalentTo(["c"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["c"]);
    }

    [Test]
    public async Task A_Drawn_Chart_Re_Described_As_Vector_Comes_Off_With_A_Notice()
    {
        // The server re-lists a drawn chart as vector tiles: the raster
        // layer would draw it blank, so it comes off; the helm is told and
        // the choice stays saved.
        var saved = new ChartFakeSettings(enabled: ["c1"]);
        var (ctrl, js, settings, _, _) = New(saved);
        await ctrl.RestoreAsync([Chart("c1")]);
        var vector = Chart("c1");
        vector.Format = "pbf";

        await ctrl.RestoreAsync([vector]);

        await Assert.That(js.Removed).IsEquivalentTo(["c1"]);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
        await Assert.That(_infos).IsEquivalentTo([("Chart", "vector charts are not supported yet; hidden")]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["c1"]);
    }

    [Test]
    public async Task Seeding_Skips_A_Sea_Map_Ona_Cannot_Draw()
    {
        // A vector "sea map" would only be refused with a toast on the
        // helm's first visit.
        var (ctrl, js, settings, _, errors) = New();
        var vectorSeaMap = VectorChart("v1");
        vectorSeaMap.Name = "Bahamas sea map";
        List<SignalkChart> listed = [.. BuiltInCharts.All, vectorSeaMap];
        await ctrl.RestoreAsync(listed);

        await ctrl.SeedDefaultsOnceAsync(listed);
        await ctrl.WhenIdleAsync();

        await Assert.That(errors).IsEmpty();
        await Assert.That(ChartLayerController.IsSeedDefault(vectorSeaMap)).IsFalse();
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo([BuiltInCharts.OsmIdentifier, BuiltInCharts.OpenSeaMapIdentifier]);
        await Assert.That(js.Added).DoesNotContain("v1");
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
                new ChartLayerController.SavedChart("v1", "Vector v1", "vector charts are not supported yet"),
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
        // A listed raster chart JS refuses keeps its own Layers row; it
        // isn't one the helm needs to remove.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        js.FailAdds = 1;

        var restore = ctrl.RestoreAsync(OnlineList("sk-a"));

        await Assert.That(ctrl.SavedNotDrawn).IsEmpty();
        await DriveAsync(restore);
    }

    [Test]
    public async Task Remove_Saved_Forgets_The_Choice_And_The_Chip()
    {
        // The chart was deleted from the server for good: the explicit
        // remove stops it coming back on every boot.
        var saved = new ChartFakeSettings(enabled: ["sk-gone", "osm"], quickBar: ["sk-gone", "osm"]);
        var (ctrl, js, settings, _, errors) = New(saved);
        await ctrl.RestoreAsync(OfflineList());
        int version = ctrl.QuickBarVersion;

        await ctrl.RemoveSavedAsync("sk-gone");

        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm"]);
        await Assert.That(settings.QuickBarChartIds).IsEquivalentTo(["osm"]);
        await Assert.That(ctrl.QuickBarVersion).IsEqualTo(version + 1);
        await Assert.That(ctrl.SavedNotDrawn).IsEmpty();
        await Assert.That(js.Removed).IsEmpty();
        await Assert.That(errors).IsEmpty();
    }

    // --- Engine reset ---

    [Test]
    public async Task Reset_Draws_Every_Drawn_Chart_Again_And_Pushes_The_Order()
    {
        // The GL context was lost with three charts drawn: they come back
        // in catalog order, the saved order is pushed after them, and the
        // chips never blink off. Nothing is written.
        var saved = new ChartFakeSettings(enabled: ["sk-a", "sk-b", "osm"], order: ["sk-b", "osm", "sk-a"]);
        var (ctrl, js, settings, _, _) = New(saved);
        await ctrl.RestoreAsync(OnlineList("sk-a", "sk-b"));
        js.Added.Clear();
        int writes = settings.EnabledWrites + settings.QuickBarWrites + settings.OrderWrites;
        int pushes = js.OrderPushes.Count;
        int drawnChanges = 0;
        ctrl.OnDrawnChanged = () => drawnChanges++;

        await ctrl.ResetAsync();

        await Assert.That(js.Added).IsEquivalentTo(["osm", "sk-a", "sk-b"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(js.OrderPushes.Count).IsEqualTo(pushes + 1);
        await Assert.That(js.OrderPushes[^1]).IsEquivalentTo(["sk-b", "osm", "sk-a"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm", "sk-a", "sk-b"]);
        await Assert.That(drawnChanges).IsEqualTo(0);
        await Assert.That(settings.EnabledWrites + settings.QuickBarWrites + settings.OrderWrites).IsEqualTo(writes);
    }

    [Test]
    public async Task Reset_Draws_Nothing_That_Is_Not_Wanted_Or_Drawable()
    {
        // A saved vector chart and an unlisted one stay off; with nothing
        // drawn there is no order to push.
        var saved = new ChartFakeSettings(enabled: ["v1", "sk-gone"]);
        var (ctrl, js, _, _, _) = New(saved);
        await ctrl.RestoreAsync([VectorChart("v1")]);

        await ctrl.ResetAsync();

        await Assert.That(js.AddAttempts).IsEqualTo(0);
        await Assert.That(js.OrderPushAttempts).IsEqualTo(0);
        await Assert.That(js.Removed).IsEmpty();
    }

    [Test]
    public async Task Reset_Twice_Ends_As_One()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        await ctrl.RestoreAsync(OnlineList("sk-a"));

        await ctrl.ResetAsync();
        await ctrl.ResetAsync();

        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(js.Added).IsEquivalentTo(["sk-a", "sk-a", "sk-a"]);
        await Assert.That(js.Removed).IsEmpty();
    }

    [Test]
    public async Task Reset_With_An_Add_In_Flight_Removes_Before_It_Adds_Again()
    {
        // The add was out when the engine reset: it may have landed on the
        // old engine (gone) or the new one (still there). The loop removes
        // (a no-op in JS without a layer) and adds again, one call at a
        // time, so either way exactly one layer ends up drawn.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;
        var restore = ctrl.RestoreAsync(OnlineList("sk-a"));

        var reset = ctrl.ResetAsync();
        await Assert.That(js.Added).IsEquivalentTo(["sk-a"]);
        js.AddGates.Remove("sk-a");
        gate.SetResult();
        await Task.WhenAll(restore, reset).WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(js.Calls).IsEquivalentTo(["add:sk-a", "remove:sk-a", "add:sk-a"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
    }

    [Test]
    public async Task Reset_During_A_Retry_Wait_Tries_The_New_Engine_At_Once()
    {
        // The old engine refused the add while it went away, and the loop
        // waits to retry when the engine resets: the wait ends at once (no
        // clock moves here) and the chart is drawn on the new engine, after
        // a remove, as for any call that may have landed either side.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        js.FailAdds = 1;
        var restore = ctrl.RestoreAsync(OnlineList("sk-a"));

        var reset = ctrl.ResetAsync();
        await Task.WhenAll(restore, reset).WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(js.Calls).IsEquivalentTo(["add:sk-a", "remove:sk-a", "add:sk-a"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
    }

    [Test]
    public async Task A_Reset_Restarts_The_Retry_Schedule()
    {
        // Three refusals from the engine that is going leave the loop on
        // its last wait; the new engine refuses once more while it starts.
        // That is a first refusal on a fresh schedule, not a give-up.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, errors) = New(saved);
        js.FailAdds = 4;
        var restore = ctrl.RestoreAsync(OnlineList("sk-a"));
        for (int i = 0; i < 200 && js.AddAttempts < 3; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Yield();
        }
        await Assert.That(js.AddAttempts).IsEqualTo(3);

        var reset = ctrl.ResetAsync();
        await DriveAsync(Task.WhenAll(restore, reset));
        FlushToasts();

        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.GaveUp).IsEmpty();
        await Assert.That(errors.Exists(e => e.msg.StartsWith("still could not", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task Reset_With_A_Remove_In_Flight_Removes_Again()
    {
        // The helm switched the chart off and the remove was out when the
        // engine reset: it may have landed on the old engine only, so the
        // loop removes once more and the chart ends off.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        await ctrl.RestoreAsync(OnlineList("sk-a"));
        var gate = new TaskCompletionSource();
        js.RemoveGates["sk-a"] = gate;
        var off = ctrl.ToggleAsync(Chart("sk-a", "sk-a"), false);

        var reset = ctrl.ResetAsync();
        js.RemoveGates.Remove("sk-a");
        gate.SetResult();
        await Task.WhenAll(off, reset).WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(js.Calls).IsEquivalentTo(["add:sk-a", "remove:sk-a", "remove:sk-a"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ctrl.EnabledCharts).IsEmpty();
    }

    [Test]
    public async Task A_Restore_Runs_An_Unknown_Ids_Loop_That_Gave_Up()
    {
        // The engine reset with an add out, the helm then switched the
        // chart off and every remove was refused until the loop gave up.
        // JS may still hold that layer: the next list runs its loop again.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;
        var restore = ctrl.RestoreAsync(OnlineList("sk-a"));
        var reset = ctrl.ResetAsync();
        js.AddGates.Remove("sk-a");
        js.FailRemoves = 4;
        var off = ctrl.ToggleAsync(Chart("sk-a", "sk-a"), false);
        gate.SetResult();
        await DriveAsync(Task.WhenAll(restore, reset, off));
        await Assert.That(ctrl.GaveUp).Contains("sk-a");

        await ctrl.RestoreAsync(OfflineList());

        await Assert.That(js.Removed).IsEquivalentTo(["sk-a"]);
        await Assert.That(ctrl.GaveUp).IsEmpty();
    }

    [Test]
    public async Task A_Chart_That_Won_t_Go_After_A_Reset_Is_Told_Of_By_Its_Name()
    {
        // The reset came with the remove out, and the new list no longer
        // carries the chart: nothing but its last add says what it is called.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, errors) = New(saved);
        await ctrl.RestoreAsync([Chart("sk-a", "Alpha")]);
        var gate = new TaskCompletionSource();
        js.RemoveGates["sk-a"] = gate;
        var gone = ctrl.RestoreAsync([]);
        var reset = ctrl.ResetAsync();
        js.RemoveGates.Remove("sk-a");
        js.FailRemoves = int.MaxValue;
        gate.SetResult();
        await DriveAsync(Task.WhenAll(gone, reset));
        FlushToasts();

        await Assert.That(errors.Select(e => e.name).Distinct()).IsEquivalentTo(["Alpha"]);
        await Assert.That(errors[^1].msg).StartsWith("still could not disable");
    }

    [Test]
    public async Task A_Tap_Is_Judged_By_The_Listed_Descriptor()
    {
        // A chip rendered before the list re-described the chart as vector
        // tiles: the tap is refused by what the list says now. And the
        // other way round, a chart the list now lists as raster is drawn.
        var (ctrl, js, settings, _, errors) = New();
        var raster = Chart("c1");
        var vector = Chart("c1");
        vector.Format = "pbf";
        await ctrl.RestoreAsync([vector, Chart("c2")]);

        await ctrl.ToggleAsync(raster, true);
        await Assert.That(errors.Select(e => e.msg)).IsEquivalentTo(["vector charts are not supported yet"]);
        await Assert.That(settings.EnabledChartIds).IsEmpty();

        var vectorC2 = Chart("c2");
        vectorC2.Format = "pbf";
        await ctrl.ToggleAsync(vectorC2, true);
        await Assert.That(js.Added).IsEquivalentTo(["c2"]);
    }

    [Test]
    public async Task A_Call_Refused_Before_The_Reset_Is_Tried_Again_At_Once()
    {
        // JS refused the add while the engine was going; the new engine is
        // tried at once, not after the retry wait, and without a toast.
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, errors) = New(saved);
        var gate = new TaskCompletionSource();
        js.AddGates["sk-a"] = gate;
        var restore = ctrl.RestoreAsync(OnlineList("sk-a"));
        var reset = ctrl.ResetAsync();
        js.AddGates.Remove("sk-a");

        gate.SetException(new Microsoft.JSInterop.JSException("context lost"));
        await Task.WhenAll(restore, reset).WaitAsync(TimeSpan.FromSeconds(10));
        FlushToasts();

        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["sk-a"]);
        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task Reset_After_The_Page_Went_Does_Nothing()
    {
        var saved = new ChartFakeSettings(enabled: ["sk-a"]);
        var (ctrl, js, _, _, _) = New(saved);
        await ctrl.RestoreAsync(OnlineList("sk-a"));
        ctrl.MarkDisposed();

        await ctrl.ResetAsync();

        await Assert.That(js.AddAttempts).IsEqualTo(1);
    }

    // --- The vector base map ---

    private static SignalkChart VectorBase(string? url = "https://tiles.example/{z}/{x}/{y}.pbf") =>
        BuiltInCharts.VectorBase(url);

    [Test]
    public async Task The_Vector_Base_Map_Starts_Below_Every_Chart()
    {
        // Its land areas would hide a nautical chart drawn already.
        var saved = new ChartFakeSettings(enabled: ["osm", "sk-a"], quickBar: ["osm", "sk-a"], order: ["osm", "sk-a"]);
        var (ctrl, js, settings, _, errors) = New(saved);
        await ctrl.RestoreAsync([.. BuiltInCharts.All, VectorBase(), Chart("sk-a"), Chart("sk-b")]);

        await ctrl.EnableAsync([Chart("sk-b"), VectorBase()]);

        await Assert.That(string.Join(",", settings.ChartOrder)).IsEqualTo("osm-vector,osm,sk-a,sk-b");
        await Assert.That(js.Added).Contains("osm-vector");
        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task The_Vector_Base_Map_Is_Drawn_By_Its_Style_From_Zoom_0()
    {
        var (ctrl, js, _, _, _) = New(new ChartFakeSettings(enabled: ["osm-vector", "openseamap"]));
        await ctrl.RestoreAsync([VectorBase(), .. BuiltInCharts.All]);

        await Assert.That(js.Added).IsEquivalentTo(["osm-vector", "openseamap"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(js.VectorStyleCalls).IsEquivalentTo(["osm-base", null], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(js.MinZoomCalls).IsEquivalentTo([0, 1], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Vector_Base_Map_Takes_The_Raster_Ones_Place_And_Gives_It_Back()
    {
        // The raster map covers all of the vector one below it.
        var saved = new ChartFakeSettings(enabled: ["osm", "sk-a"], quickBar: ["osm", "sk-a"], order: ["osm", "sk-a"]);
        var (ctrl, js, settings, _, errors) = New(saved);
        List<SignalkChart> list = [.. BuiltInCharts.All, VectorBase(), Chart("sk-a")];
        await ctrl.RestoreAsync(list);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm", "sk-a"]);

        await ctrl.ToggleAsync(VectorBase(), true);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm-vector", "sk-a"]);
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm", "osm-vector", "sk-a"]);

        // Its switch in Settings goes off, and on again.
        await ctrl.RestoreAsync([.. BuiltInCharts.All, Chart("sk-a")]);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm", "sk-a"]);
        await ctrl.RestoreAsync(list);
        await Assert.That(ctrl.EnabledCharts).IsEquivalentTo(["osm-vector", "sk-a"]);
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
        const string Waiting = "waiting for the internet; it appears once there is a connection";
        var (ctrl, js, settings, _, errors) = New();
        await ctrl.RestoreAsync([.. BuiltInCharts.All, VectorBase(null)]);

        await ctrl.ToggleQuickBarAsync(VectorBase(null), true);

        await Assert.That(_infos).IsEquivalentTo([("OpenStreetMap vector", Waiting)]);
        await Assert.That(errors).IsEmpty();
        await Assert.That(js.Added).IsEmpty();
        await Assert.That(settings.EnabledChartIds).Contains("osm-vector");
        await Assert.That(ctrl.SavedNotDrawn).IsEquivalentTo(
            [new ChartLayerController.SavedChart("osm-vector", "OpenStreetMap vector", Waiting)]);

        await ctrl.RestoreAsync([.. BuiltInCharts.All, VectorBase()]);

        await Assert.That(js.Added).IsEquivalentTo(["osm-vector"]);
        await Assert.That(ctrl.SavedNotDrawn).IsEmpty();
    }

    [Test]
    public async Task The_Vector_Base_Map_Switched_Off_In_Settings_Keeps_Its_Choice_Quietly()
    {
        var saved = new ChartFakeSettings(enabled: ["osm-vector"], quickBar: ["osm-vector"], order: ["osm-vector"]);
        var (ctrl, js, settings, _, errors) = New(saved);

        await ctrl.RestoreAsync(BuiltInCharts.All);

        await Assert.That(js.Added).IsEmpty();
        await Assert.That(ctrl.SavedNotDrawn).IsEmpty();
        await Assert.That(errors.Concat(_infos)).IsEmpty();
        await Assert.That(settings.EnabledChartIds).IsEquivalentTo(["osm-vector"]);
    }

    [Test]
    public async Task The_Vector_Base_Map_Is_Not_Switched_On_For_The_Helm() =>
        await Assert.That(ChartLayerController.IsSeedDefault(VectorBase())).IsFalse();
}
