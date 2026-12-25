using OnaPlotter.Engine.Vector;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Owns the chart-tile-layer lifecycle: the helm's chart choices, the
/// quick bar, the draw order, and the layers that show them.
/// Decouples the helm-driven decisions (which charts are on, in what
/// order, in the quick bar) from the page's view-model concerns
/// (caching the filtered list, paging re-renders).
///
/// <para>A declarative reconciler. Desired state is the helm's
/// choice: the wanted set (persisted as
/// <see cref="IChartSettings.EnabledChartIds"/>), the quick bar, and the
/// latest chart list with its descriptors (the built-ins always own
/// their reserved ids). Applied state is what JS has: one descriptor per
/// drawn layer. Taps, restores, seeding and list changes only change
/// desired state, persist it and kick the reconcile loop of the ids they
/// touched. Each id has at most one loop; it re-reads desired state
/// after every JS call and adds, removes or rebuilds until the layer
/// matches, retrying a refused call on <see cref="RetrySchedule"/>.
/// So no interleaving of taps and JS answers can save an outcome over a
/// choice: settings are only ever written from desired state, and a JS
/// failure never changes it.</para>
///
/// <para>Rules that follow: a layer is drawn exactly when its chart is
/// wanted, listed, has a tile URL and is a kind Ona draws
/// (<see cref="SignalkChart.IsRenderable"/>). A saved chart the server doesn't
/// list (server not up yet, provider unmounted, chart deleted) stays
/// saved and is drawn once a later list carries it; a drawn chart that a
/// later list drops is taken off the map (its saved choice stays), so no
/// layer is ever drawn without its Layers row and chip. Ids are never
/// pruned against a list: a charts plugin still scanning its MBTiles
/// looks the same as a deleted chart. Switching a chart on gives it a
/// quick-bar chip and a slot in the draw order; only an explicit off
/// (chip, Layers untick, the "saved, not drawn" row's remove) removes
/// the wanted id.</para>
///
/// <para>Charts Ona cannot draw (the server's vector ones, style, S-57,
/// WMS, ...): switching one on is refused with a toast and changes no desired state, so it
/// never gets a chip, an order slot or a saved id; a raster tile layer
/// would draw it blank without an error. A saved id whose chart the list
/// describes as one is skipped quietly and stays saved, so a later
/// descriptor (or classifier) that can be drawn brings it back.</para>
///
/// <para>One reference map: the vector base map and the built-in
/// OpenStreetMap show the same, and the raster one would cover the other. So
/// while the vector map is wanted and can be drawn it takes the raster one's
/// place, whose choice stays saved and which comes back with the vector map
/// off, unlisted or without tiles. Switching the raster one on switches the
/// vector map off.</para>
///
/// <para>Engine reset: <see cref="ResetAsync"/> is the hook for a map
/// engine that lost every layer (a WebGL context loss); applied state is
/// dropped and the loops draw the desired state again.</para>
///
/// <para>Contract with JS: only the <see cref="IMapOverlaysJs"/> chart
/// methods are called (add, remove, order), and each id has at most one
/// add or remove in flight, because only its loop calls them.</para>
///
/// <para>Lifecycle: instantiated by Map.razor in <c>OnAfterRenderAsync</c>
/// once the chart engine has opened. The settings must be
/// initialised before construction (<c>SettingsBootstrap</c> loads them
/// before the first render): the constructor reads the wanted set and
/// the quick bar. <see cref="MarkDisposed"/> goes with the JS wrapper's:
/// loops stop and nothing is persisted after it.</para>
///
/// <para>Threading: Blazor WASM is single-threaded; every continuation
/// runs on the one WASM thread. Calls interleave at their awaits, which
/// the reconciler is built for, but never run at the same time: nothing
/// here is thread-safe. Work .NET queues to the thread pool (the extra
/// continuations when several callers await one loop) runs later on that
/// one thread. Tests drive it on <c>SingleThreadedExecutor</c> for the
/// same reason.</para>
/// </summary>
public sealed class ChartLayerController
{
    /// <summary>Waits before retrying a JS call the browser refused;
    /// after the last one the loop gives up until the next kick (a tap,
    /// a list change) and says so.</summary>
    public static readonly IReadOnlyList<TimeSpan> RetrySchedule =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(10),
    ];

    private readonly IMapOverlaysJs _overlaysJs;
    private readonly IChartSettings _settings;
    private readonly IMapDisplaySettings _display;
    /// <summary>Failure and notice toasts raised within this window are
    /// shown as one per message, naming every chart.</summary>
    internal static readonly TimeSpan ToastWindow = TimeSpan.FromMilliseconds(500);

    private readonly TimeProvider _time;
    private readonly ILogger<ChartLayerController> _logger;
    private readonly Action<string, string> _toastError;       // (chart names, message)
    private readonly Action<string, string> _toastInfo;        // (chart names, message)
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposedToken;
    /// <summary>Ends every retry wait at once: cancelled (and replaced) by
    /// an engine reset, so a loop waiting out a refusal from the engine
    /// that went tries the new one now; linked to the page's lifetime.</summary>
    private CancellationTokenSource _retryWaitCts;

    // Desired state.
    private readonly HashSet<string> _wanted = new(StringComparer.Ordinal);
    private readonly HashSet<string> _quickBar = new(StringComparer.Ordinal);
    /// <summary>Latest descriptor per listed id.</summary>
    private Dictionary<string, SignalkChart> _listed = new(StringComparer.Ordinal);
    /// <summary>The listed ids in catalog order. Code that walks charts in
    /// an order that shows (order slots, the reorder padding, which loop
    /// starts first) walks this, not the saved set, which walks in the
    /// order the helm switched charts on.</summary>
    private List<string> _listedOrder = [];
    /// <summary>Ids switched on or restored that still need an order slot.</summary>
    private readonly HashSet<string> _needOrderSlot = new(StringComparer.Ordinal);

    // Applied state.
    private readonly Dictionary<string, SignalkChart> _applied = new(StringComparer.Ordinal);
    private readonly HashSet<string> _drawn = new(StringComparer.Ordinal);
    /// <summary>What each chart was called at its last add, for a toast
    /// about a layer that is neither applied nor listed any more.</summary>
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    /// <summary>Ids whose layer JS may or may not hold: their loop was
    /// running when the engine reset, so a call it had out may have landed
    /// on either side of it. The loop removes the layer (a no-op in JS when
    /// there is none) before it adds again.</summary>
    private readonly HashSet<string> _unknown = new(StringComparer.Ordinal);
    /// <summary>Bumps on every <see cref="ResetAsync"/>, so a loop knows a
    /// JS answer it awaited predates the reset.</summary>
    private int _resetEpoch;

    // The reconciler.
    private readonly Dictionary<string, Task> _loops = new(StringComparer.Ordinal);
    /// <summary>True while a call's synchronous part runs (kicking loops,
    /// whose first JS answers can arrive at once): the order is pushed
    /// and toasts are shown once it ends, not per loop.</summary>
    private bool _inBatch;
    /// <summary>Layers added so far, and how many of them JS had when it
    /// last took an order push: a layer added since is on top (JS stacks
    /// every new layer there) until the next push.</summary>
    private int _addsSeen;
    private int _addsPushed;
    private OrderPush? _pushInFlight;
    private OrderPush? _pushRefused;
    private int _pushSeq;
    private int _pushAccepted;
    private bool _pushFailing;
    private bool _pushRetryUsed;
    private bool _pushRetryPending;
    /// <summary>The drawn charts in the order last pushed.</summary>
    private List<string> _pushedStack = [];
    private readonly List<(bool Error, string Name, string Message)> _toasts = [];
    private bool _toastFlushPending;
    /// <summary>Ids whose loop gave up and that aren't in line since
    /// (tests).</summary>
    private readonly HashSet<string> _gaveUp = new(StringComparer.Ordinal);
    private bool _haveList;
    private bool _disposed;
    /// <summary><see cref="SavedNotDrawn"/>, built on the first read after
    /// the wanted set or the list changed.</summary>
    private List<SavedChart>? _savedNotDrawn;

    /// <summary>Chart ids drawn on the map, as of each chart's last settled
    /// loop (a rebuild in progress still counts as drawn). Bound directly
    /// into LayersPanel (which expects a <see cref="HashSet{T}"/>) and
    /// the quick-bar chips. Callers must NOT mutate from outside; the
    /// controller owns the lifecycle.</summary>
    public HashSet<string> EnabledCharts => _drawn;

    /// <summary>User-curated quick-bar set, loaded from the settings on
    /// construction. Same binding rationale + caveat as
    /// <see cref="EnabledCharts"/>.</summary>
    public HashSet<string> QuickBarCharts => _quickBar;

    /// <summary>Charts whose loop gave up and that aren't in line since.</summary>
    internal IReadOnlySet<string> GaveUp => _gaveUp;

    /// <summary>
    /// Saved chart choices that can't be drawn now, for the Layers panel's
    /// "saved, not drawn" rows: the list doesn't carry the chart (server
    /// down, chart deleted), gives it no tile URL, or describes a kind Ona
    /// can't draw. Listed ones first, in catalog order, then the rest by
    /// id. Empty until the first list arrives, while every saved chart is
    /// still unlisted. A chart whose layer is only failing is not here: its
    /// own Layers row shows it.
    /// </summary>
    public IReadOnlyList<SavedChart> SavedNotDrawn => _savedNotDrawn ??= BuildSavedNotDrawn();

    /// <summary>A saved choice that can't be drawn, and why (Layers text).</summary>
    public readonly record struct SavedChart(string Id, string Name, string Reason);

    /// <summary>Bumps on every change to <see cref="QuickBarCharts"/>, so
    /// a renderer can cache what it derives from the set.</summary>
    public int QuickBarVersion { get; private set; }

    /// <summary>Optional hook invoked when the chart order or
    /// availability set changes. The page uses it to re-sort
    /// <c>availableCharts</c> via <see cref="ApplyOrder"/>.</summary>
    public Action? OnChartOrderChanged { get; set; }

    /// <summary>Raised when <see cref="EnabledCharts"/> changes. Most layer
    /// changes land after the call that set them off has returned (a
    /// seeded add, a retry that succeeds, a slow JS answer), so the page
    /// re-renders its chips on this rather than only after its own
    /// calls. Raised once per loop that changed the set, when it settles;
    /// a restore of several charts raises it once per chart, so the page
    /// throttles its renders.</summary>
    public Action? OnDrawnChanged { get; set; }

    public ChartLayerController(
        IMapOverlaysJs overlaysJs,
        IChartSettings settings,
        IMapDisplaySettings display,
        TimeProvider time,
        ILogger<ChartLayerController> logger,
        Action<string, string> toastError,
        Action<string, string> toastInfo)
    {
        _overlaysJs = overlaysJs ?? throw new ArgumentNullException(nameof(overlaysJs));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _display = display ?? throw new ArgumentNullException(nameof(display));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _toastError = toastError ?? throw new ArgumentNullException(nameof(toastError));
        _toastInfo = toastInfo ?? throw new ArgumentNullException(nameof(toastInfo));
        _disposedToken = _disposeCts.Token;
        _retryWaitCts = CancellationTokenSource.CreateLinkedTokenSource(_disposedToken);
        _wanted.UnionWith(_settings.EnabledChartIds);
        _quickBar.UnionWith(_settings.QuickBarChartIds);
    }

    /// <summary>The owning page is gone: loops stop at their next step and
    /// nothing is persisted (the JS wrapper answers every call silently by
    /// then, so "drawn" no longer means anything).</summary>
    public void MarkDisposed()
    {
        if (_disposed) return;
        _disposed = true;
        _disposeCts.Cancel();
    }

    // --- Desired-state changes ---

    /// <summary>
    /// Takes <paramref name="listed"/> as the chart list (the page calls it
    /// with every list the catalog holds): draws the wanted charts it
    /// carries, rebuilds drawn charts whose descriptor changed (tile URL,
    /// bounds, zoom range, attribution, overlay role), takes off drawn
    /// charts it no longer carries, and gives wanted charts it carries a
    /// chip and an order slot. Restoring doesn't change the helm's choice,
    /// so the wanted set isn't written.
    /// </summary>
    public Task RestoreAsync(IEnumerable<SignalkChart> listed)
    {
        var next = new Dictionary<string, SignalkChart>(StringComparer.Ordinal);
        var nextOrder = new List<string>();
        foreach (var chart in listed)
            if (next.TryAdd(chart.Identifier, Owned(chart))) nextOrder.Add(chart.Identifier);
        // The new list's charts first, then the ones it drops (the old
        // list's order), then any other drawn chart.
        var touched = new List<string>(nextOrder);
        touched.AddRange(_listedOrder.Where(id => !next.ContainsKey(id)));
        touched.AddRange(_applied.Keys.Where(id => !next.ContainsKey(id) && !_listed.ContainsKey(id)).Order(StringComparer.Ordinal));
        // An id an engine reset left unknown whose loop gave up: JS may
        // still hold a layer for it, so its loop runs again.
        foreach (var id in _unknown)
            if (!touched.Contains(id)) touched.Add(id);
        InBatch(() =>
        {
            // A drawn chart the server stops offering comes off the map
            // below; say so, or it would just vanish.
            // So does one it now describes as a kind Ona can't draw.
            foreach (var id in touched)
            {
                if (!_wanted.Contains(id) || !_applied.TryGetValue(id, out var shown)) continue;
                if (!next.TryGetValue(id, out var listedNow))
                {
                    _logger.LogInformation("Chart {Id} is no longer in the server's chart list; hiding it until it is back", id);
                    Report(error: false, shown.Name, "no longer offered by the server; hidden until it is back");
                }
                else if (ChartRenderKindText.Refusal(listedNow) is { } refusal)
                {
                    _logger.LogInformation("Chart {Id} is now listed as {Kind}; hiding it", id, listedNow.RenderKind);
                    Report(error: false, shown.Name, $"{refusal}; hidden");
                }
            }
            _listed = next;
            _listedOrder = nextOrder;
            _haveList = true;
            _savedNotDrawn = null;
            // In catalog order, so charts without a slot yet keep the
            // server's order among themselves (IChartSettings.ChartOrder).
            // A chart Ona can't draw gets neither: its chip could only
            // toast.
            foreach (var id in _listedOrder)
                if (_wanted.Contains(id) && _listed[id].IsRenderable) Adopt(id);
            Kick(touched);
        });
        return PersistAndSettleAsync(touched);
    }

    /// <summary>
    /// Switches charts on (taps): wanted, with a chip and an order slot,
    /// persisted at once, drawn by the reconciler. A chart Ona can't draw
    /// is refused with a toast (one per message, naming every chart the
    /// call refused) and changes nothing.
    /// </summary>
    public Task EnableAsync(IEnumerable<SignalkChart> charts)
    {
        List<string> touched = [];
        InBatch(() =>
        {
            var drawable = new List<SignalkChart>();
            foreach (var chart in charts)
            {
                // The list's descriptor, not the one a render that predates
                // it passed in: it says what would be drawn.
                var current = _haveList && _listed.TryGetValue(chart.Identifier, out var listed) ? listed : Owned(chart);
                if (ChartRenderKindText.Refusal(current) is { } refusal)
                    Report(error: true, current.Name, refusal);
                else
                {
                    // Wanted all the same: it is drawn once it has tiles.
                    if (ChartRenderKindText.MissingTiles(current) is { } missing)
                        Report(error: false, current.Name, missing);
                    drawable.Add(chart);
                }
            }
            touched = Want(drawable);
            if (touched.Contains(BuiltInCharts.OsmIdentifier) && !touched.Contains(BuiltInCharts.OsmVectorIdentifier)
                && VectorBaseTakesOver && _wanted.Remove(BuiltInCharts.OsmVectorIdentifier))
                touched.Add(BuiltInCharts.OsmVectorIdentifier);
            Kick(touched);
        });
        return PersistAndSettleAsync(touched);
    }

    /// <summary>
    /// Toggles a chart on (<see cref="EnableAsync"/>, which refuses a chart
    /// Ona can't draw) or off. Off is the helm's explicit choice and the
    /// way a chart leaves the wanted set; it is saved at once, whatever JS
    /// then makes of the remove, and never refused.
    /// </summary>
    public Task ToggleAsync(SignalkChart chart, bool enabled) =>
        enabled ? EnableAsync([chart]) : DisableAsync(chart);

    /// <summary>
    /// Layers-panel checkbox toggles membership of the quick-bar set
    /// (curation). Rendering is controlled by the quick bar itself.
    /// On untick we also switch the chart off so a removed chart
    /// doesn't linger as a ghost layer (or come back on the next
    /// restore) without a chip to toggle it off; on tick we activate
    /// the chart so the membership tap doubles as "I want this chart"
    /// and a separate quick-bar tap isn't required. A tick on a chart Ona
    /// can't draw is refused like <see cref="EnableAsync"/>, so it never
    /// joins the bar.
    /// </summary>
    public Task ToggleQuickBarAsync(SignalkChart chart, bool inQuickBar)
    {
        if (inQuickBar) return EnableAsync([chart]);
        if (_quickBar.Remove(chart.Identifier)) QuickBarVersion++;
        return DisableAsync(chart);
    }

    /// <summary>
    /// First-run seeding: switches on the built-in OSM + OpenSeaMap pair
    /// plus any server chart whose name reads as "seamap", so the map
    /// isn't blank on a first visit, and marks the seeding done once that
    /// choice is saved (drawing is the reconciler's job, and a saved
    /// choice is drawn again on every visit). Runs once in a device's
    /// history: re-seeding whenever the saved set is empty would undo the
    /// helm's choice to switch every chart off (common with offline
    /// tiles), including an off made while the seed is still drawing. Not
    /// marked done without a list (none fetched yet) or once the page is
    /// gone (nothing was saved, or the choice was saved but not marked: the
    /// next visit seeds the same charts again, which changes nothing).
    /// It returns once the choice is saved and marked, without waiting
    /// for the layers: a refused add retries for up to 14 s, which must
    /// not hold up the Map page's bootstrap.
    /// <para>Only the built-ins are listed when the server is offline,
    /// refuses the read or has not finished scanning its charts, so no
    /// Signal K "seamap" chart is seeded: seeding is a one-time default,
    /// and enabling charts that turn up later would override whatever the
    /// helm picked meanwhile.</para>
    /// </summary>
    public async Task SeedDefaultsOnceAsync(IReadOnlyList<SignalkChart> listed)
    {
        if (_settings.ChartsSeeded || _disposed || listed.Count == 0) return;
        InBatch(() => Kick(Want(listed.Where(IsSeedDefault))));
        await PersistAsync();
        if (_disposed) return;
        await _settings.MarkChartsSeededAsync();
    }

    /// <summary>The built-ins (matched by id: a server could also publish
    /// a chart named "OpenStreetMap") and any chart named like a sea
    /// map, if Ona can draw it: a vector "seamap" would only be refused on
    /// the helm's first visit. The vector base map is the helm's to switch
    /// on.</summary>
    public static bool IsSeedDefault(SignalkChart chart) =>
        chart.IsRenderable
        && (BuiltInCharts.All.Any(b => b.Identifier == chart.Identifier)
            || chart.Name.Contains("seamap", StringComparison.OrdinalIgnoreCase)
            || chart.Name.Contains("sea map", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The Layers panel's explicit remove for a saved chart that isn't
    /// drawn (<see cref="SavedNotDrawn"/>): forgets the choice and the
    /// chip, so a chart deleted from the server, or one Ona can't draw,
    /// stops coming back. Its draw-order slot stays, as on any off.
    /// </summary>
    public Task RemoveSavedAsync(string id)
    {
        if (_quickBar.Remove(id)) QuickBarVersion++;
        return ForgetAsync(id);
    }

    /// <summary>
    /// The map engine lost every layer (a WebGL context loss, a new engine
    /// session): every applied descriptor counts as not applied and the
    /// loops draw the desired state again, then push the order. Desired
    /// state and settings are untouched, and nothing is drawn that wasn't
    /// wanted. Idempotent. Completes once the touched layers are in line
    /// (or their loops gave up).
    /// </summary>
    public Task ResetAsync()
    {
        if (_disposed) return Task.CompletedTask;
        _resetEpoch++;
        // A running loop can't tell which side of the reset its call out
        // landed on; one waiting to retry holds nothing either way, and
        // pays one remove.
        _unknown.UnionWith(_loops.Keys);
        var affected = new HashSet<string>(_applied.Keys, StringComparer.Ordinal);
        affected.UnionWith(_wanted);
        affected.UnionWith(_unknown);
        _applied.Clear();
        // JS holds no draw order now; every re-add counts as an add, which
        // pushes it again. A refusal run of the engine that went says
        // nothing about the new one.
        _pushFailing = false;
        _pushRetryUsed = false;
        // Retry waits end now and start the new engine on a fresh schedule.
        var waits = _retryWaitCts;
        _retryWaitCts = CancellationTokenSource.CreateLinkedTokenSource(_disposedToken);
        waits.Cancel();
        waits.Dispose();
        var touched = _listedOrder.Where(affected.Contains)
            .Concat(affected.Where(id => !_listed.ContainsKey(id)).Order(StringComparer.Ordinal))
            .ToList();
        InBatch(() => Kick(touched));
        return SettleAsync(touched);
    }

    private Task DisableAsync(SignalkChart chart) => ForgetAsync(chart.Identifier);

    private Task ForgetAsync(string id)
    {
        if (_wanted.Remove(id)) _savedNotDrawn = null;
        return CommitAsync([id]);
    }

    /// <summary>Marks charts wanted, with a chip and an order slot.</summary>
    private List<string> Want(IEnumerable<SignalkChart> charts)
    {
        var ids = new List<string>();
        foreach (var chart in charts)
        {
            Know(chart);
            if (_wanted.Add(chart.Identifier)) _savedNotDrawn = null;
            Adopt(chart.Identifier);
            ids.Add(chart.Identifier);
        }
        return ids;
    }

    /// <summary>Before the first list, a tapped chart counts as listed.
    /// Once a list is taken it alone says what is listed, so a tap from a
    /// render that predates it can't draw a chart the list dropped.</summary>
    private void Know(SignalkChart chart)
    {
        if (!_haveList && _listed.TryAdd(chart.Identifier, Owned(chart))) _listedOrder.Add(chart.Identifier);
    }

    /// <summary>A reserved id always means the built-in: a server chart
    /// that claims one doesn't take over its layer.</summary>
    private static SignalkChart Owned(SignalkChart chart) =>
        BuiltInCharts.All.FirstOrDefault(b => b.Identifier == chart.Identifier) ?? chart;

    private void Adopt(string id)
    {
        if (_quickBar.Add(id)) QuickBarVersion++;
        if (!_settings.ChartOrder.Contains(id)) _needOrderSlot.Add(id);
    }

    /// <summary>Kicks the touched charts' loops, persists desired state,
    /// and waits for the layers to be in line.</summary>
    private Task CommitAsync(IReadOnlyCollection<string> touched)
    {
        InBatch(() => Kick(touched));
        return PersistAndSettleAsync(touched);
    }

    private async Task PersistAndSettleAsync(IEnumerable<string> touched)
    {
        await PersistAsync();
        await SettleAsync(touched);
    }

    /// <summary>Runs a call's synchronous part as one batch: one order
    /// push and one round of toasts for everything it set off.</summary>
    private void InBatch(Action body)
    {
        _inBatch = true;
        try
        {
            body();
        }
        finally
        {
            _inBatch = false;
            if (!_toastFlushPending) FlushToasts();
        }
    }

    /// <summary>Writes whatever part of desired state differs from the
    /// saved one. Every write takes the current desired state, so writes
    /// overlapping at their awaits still end with the latest choice.</summary>
    private async Task PersistAsync()
    {
        if (_disposed) return;
        if (!_wanted.SetEquals(_settings.EnabledChartIds))
            await _settings.SetEnabledChartsAsync([.. _wanted]);
        if (_disposed) return;
        if (!_quickBar.SetEquals(_settings.QuickBarChartIds))
            await _settings.SetQuickBarChartsAsync([.. _quickBar]);
        if (_disposed || _needOrderSlot.Count == 0) return;
        // In catalog order as it stands now, so restores racing each other
        // still append in the server's order; ids no list carries yet
        // (taps before the first list) follow.
        var appended = _listedOrder.Where(_needOrderSlot.Contains)
            .Concat(_needOrderSlot.Where(id => !_listed.ContainsKey(id)).Order(StringComparer.Ordinal))
            .Where(id => !_settings.ChartOrder.Contains(id))
            .ToList();
        _needOrderSlot.Clear();
        if (appended.Count == 0) return;
        // The vector base map covers whole land areas: it starts below every
        // chart, never over a nautical one drawn already.
        var below = appended.Where(id => _listed.TryGetValue(id, out var chart) && chart.HasVectorStyle).ToList();
        await SaveOrderAsync([.. below, .. _settings.ChartOrder, .. appended.Except(below)]);
    }

    // --- The reconciler ---

    /// <summary>Starts the loop of each id that has none. Called inside a
    /// batch, so loops that finish at once (a JS call answering
    /// synchronously) don't push the order one by one.</summary>
    private void Kick(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            if (_disposed) return;
            if (!_loops.ContainsKey(id))
            {
                // A loop whose JS answers synchronously is already done (and
                // has unregistered itself) when this returns.
                var loop = ReconcileAsync(id);
                if (!loop.IsCompleted) _loops[id] = loop;
            }
            // Whether the one is drawn decides about the other.
            if (id == BuiltInCharts.OsmVectorIdentifier) Kick([BuiltInCharts.OsmIdentifier]);
        }
    }

    /// <summary>Waits for the loops of <paramref name="ids"/>, then pushes
    /// the saved order if a layer was added and nothing is still running.</summary>
    private async Task SettleAsync(IEnumerable<string> ids)
    {
        foreach (var id in ids)
            if (_loops.TryGetValue(id, out var loop)) await loop;
        await PushOrderIfQuietAsync();
    }

    /// <summary>Completes once no loop is running (tests).</summary>
    internal async Task WhenIdleAsync()
    {
        while (_loops.Count > 0) await Task.WhenAll(_loops.Values.ToList());
    }

    /// <summary>The vector base map is drawn in the raster one's place.</summary>
    private bool VectorBaseTakesOver => Target(BuiltInCharts.OsmVectorIdentifier) is { HasVectorStyle: true };

    private SignalkChart? Target(string id) =>
        id == BuiltInCharts.OsmIdentifier && VectorBaseTakesOver ? null
        : _wanted.Contains(id) && _listed.TryGetValue(id, out var chart)
            && chart.IsRenderable && chart.GetTileUrl() is not null
            ? chart
            : null;

    private bool InLine(string id)
    {
        if (_unknown.Contains(id)) return false;
        var target = Target(id);
        _applied.TryGetValue(id, out var applied);
        return target is null ? applied is null : applied is not null && ChartListMerge.SameChart(applied, target);
    }

    private List<SavedChart> BuildSavedNotDrawn()
    {
        var rows = new List<SavedChart>();
        if (!_haveList) return rows;
        foreach (var id in _listedOrder)
        {
            if (!_wanted.Contains(id)) continue;
            var chart = _listed[id];
            if (ChartRenderKindText.Refusal(chart) is { } refusal)
                rows.Add(new SavedChart(id, chart.Name, refusal));
            else if (ChartRenderKindText.MissingTiles(chart) is { } missing)
                rows.Add(new SavedChart(id, chart.Name, missing));
        }
        int listedRows = rows.Count;
        // A built-in the list lacks is one the helm switched off in Settings:
        // its choice waits there, with nothing to say here.
        foreach (var id in _wanted)
            if (!_listed.ContainsKey(id) && !BuiltInCharts.IsBuiltIn(id))
                rows.Add(new SavedChart(id, id, "not offered by the server right now"));
        rows.Sort(listedRows, rows.Count - listedRows, SavedById.Instance);
        return rows;
    }

    private sealed class SavedById : IComparer<SavedChart>
    {
        public static readonly SavedById Instance = new();
        public int Compare(SavedChart x, SavedChart y) => string.CompareOrdinal(x.Id, y.Id);
    }

    /// <summary>
    /// The one loop per id: adds, removes or rebuilds the layer (JS keys
    /// layers by id, so a rebuild removes first: a moment without the
    /// chart, never two layers) until it matches desired state, reading
    /// that state again after every JS answer. A refused call is toasted
    /// once and retried after each <see cref="RetrySchedule"/> wait,
    /// unless the helm meanwhile asked for what the layer already is.
    /// </summary>
    private async Task ReconcileAsync(string id)
    {
        int failures = 0;
        SignalkChart? failedFor = null;
        _gaveUp.Remove(id);
        try
        {
            while (!_disposed && !InLine(id))
            {
                var target = Target(id);
                // A retry for another target (the helm or the list changed
                // it during the wait) starts with a fresh schedule. A target
                // that flips at every wait would retry for as long as it
                // flips; each flip is a new list or a tap, so that is bounded
                // by what the server and the helm do.
                if (failures > 0 && !SameTarget(target, failedFor)) failures = 0;
                bool unknown = _unknown.Contains(id);
                bool adding = !unknown && !_applied.ContainsKey(id);
                string verb = adding ? "enable" : target is null ? "disable" : "update";
                int epoch = _resetEpoch;
                try
                {
                    if (adding)
                    {
                        _names[id] = target!.Name;
                        await AddLayerAsync(target);
                        // An answer from before an engine reset says nothing
                        // about the layer now: the id is unknown since.
                        if (epoch == _resetEpoch)
                        {
                            _applied[id] = target;
                            _addsSeen++;
                        }
                    }
                    else
                    {
                        await _overlaysJs.RemoveChartLayerAsync(id);
                        if (epoch == _resetEpoch)
                        {
                            _applied.Remove(id);
                            if (unknown) _unknown.Remove(id);
                        }
                    }
                    failures = 0;
                }
                catch (Microsoft.JSInterop.JSException) when (epoch != _resetEpoch)
                {
                    // Refused by the engine the reset replaced: try the new
                    // one at once, on a fresh schedule.
                    failures = 0;
                }
                catch (Microsoft.JSInterop.JSException ex)
                {
                    // A chart that cannot be added or removed must not bubble
                    // into Blazor's error UI and freeze the render pass.
                    if (InLine(id)) break;
                    var name = target?.Name ?? _names.GetValueOrDefault(id, id);
                    if (failures == RetrySchedule.Count)
                    {
                        string hint = verb == "disable"
                            ? "tap the chip to try again"
                            : "tap the chip to try again, or untick it in Layers to stop";
                        Report(error: true, name, $"still could not {verb} after {failures + 1} tries ({ex.Message}); {hint}");
                        _gaveUp.Add(id);
                        break;
                    }
                    if (failures == 0) Report(error: true, name, $"could not {verb} ({ex.Message})");
                    failedFor = target;
                    try
                    {
                        await Task.Delay(RetrySchedule[failures++], _time, _retryWaitCts.Token);
                    }
                    catch (OperationCanceledException) when (!_disposedToken.IsCancellationRequested)
                    {
                        // An engine reset ended the wait.
                    }
                    // A refusal before a reset says nothing about the new
                    // engine: its schedule starts afresh.
                    if (epoch != _resetEpoch) failures = 0;
                }
            }
        }
        catch (OperationCanceledException) when (_disposedToken.IsCancellationRequested)
        {
            // The page is gone.
        }
        finally
        {
            _loops.Remove(id);
            // EnabledCharts follows the layer once the loop settles (in
            // line, given up, or the page gone), not at each JS step: a
            // rebuild's remove and add never show the chip as off.
            if (_applied.ContainsKey(id) ? _drawn.Add(id) : _drawn.Remove(id)) DrawnChanged();
        }
        await PushOrderIfQuietAsync();
    }

    /// <summary>
    /// The one path the draw order takes to JS, once no loop is running:
    /// pushed when a layer was added since the last push (JS stacks every
    /// new layer on top: a chart re-enabled from the middle of the order,
    /// the server's charts after the built-ins) or when the saved order
    /// now ranks the drawn charts differently (a reorder, or an order slot
    /// saved only after the layer's add answered, storage being slower
    /// than JS). The comparison is against what was pushed, so it holds
    /// however the saves and the JS answers interleave.
    /// </summary>
    private async Task PushOrderIfQuietAsync() => await PushOrderIfQuietAsync(retry: false);

    private async Task PushOrderIfQuietAsync(bool retry)
    {
        if (_loops.Count > 0 || _inBatch || _disposed) return;
        var stack = _settings.ChartOrder.Where(_applied.ContainsKey).ToList();
        int adds = _addsSeen;
        if (adds == _addsPushed && stack.SequenceEqual(_pushedStack.Where(_applied.ContainsKey))) return;
        string[] order = [.. _settings.ChartOrder];
        // The same push is already on its way to JS, or was just refused
        // and its retry is pending.
        if (_pushInFlight is { } sent && sent.Same(order, adds)) return;
        if (!retry && _pushRetryPending && _pushRefused is { } refused && refused.Same(order, adds)) return;
        var push = new OrderPush(order, stack, adds, ++_pushSeq);
        _pushInFlight = push;
        try
        {
            await _overlaysJs.SetChartLayerOrderAsync(order);
            // Only what JS took counts as pushed: after a refusal the next
            // order save or settle tries again. Adds made during the push
            // stay pending (they came after the stack JS got), and an older
            // push answering after a newer one doesn't count.
            if (push.Seq > _pushAccepted)
            {
                _pushAccepted = push.Seq;
                _addsPushed = adds;
                _pushedStack = stack;
            }
            _pushFailing = false;
            _pushRetryUsed = false;
            _pushRefused = null;
        }
        catch (Microsoft.JSInterop.JSException ex)
        {
            _pushRefused = push;
            // One toast per run of refusals, batched with the rest, and one
            // retry after the first wait (the next save or settle tries
            // again too).
            if (!_pushFailing)
            {
                _pushFailing = true;
                Report(error: true, "stack", $"could not restore the draw order ({ex.Message})");
            }
            if (!_pushRetryUsed)
            {
                _pushRetryUsed = true;
                _pushRetryPending = true;
                _ = RetryPushAsync();
            }
        }
        finally
        {
            if (ReferenceEquals(_pushInFlight, push)) _pushInFlight = null;
        }
    }

    private async Task RetryPushAsync()
    {
        try
        {
            await Task.Delay(RetrySchedule[0], _time, _disposedToken);
        }
        catch (OperationCanceledException)
        {
            return;   // The page is gone.
        }
        _pushRetryPending = false;
        await PushOrderIfQuietAsync(retry: true);
    }

    /// <summary>An order push: the full order sent, the drawn charts it
    /// ranks, and the adds JS had seen by then.</summary>
    private sealed record OrderPush(string[] Order, List<string> Stack, int Adds, int Seq)
    {
        public bool Same(string[] order, int adds) => Adds == adds && Order.AsSpan().SequenceEqual(order);
    }

    private void DrawnChanged()
    {
        if (!_disposed) OnDrawnChanged?.Invoke();
    }

    private static bool SameTarget(SignalkChart? a, SignalkChart? b) =>
        a is null ? b is null : b is not null && ChartListMerge.SameChart(a, b);

    /// <summary>Queues a toast; a batch shows its own at its end, others
    /// wait <see cref="ToastWindow"/> so a burst (every chart refused by a
    /// JS regression, retries waking together) is one toast per message
    /// naming every chart, not one per chart.</summary>
    private void Report(bool error, string name, string message)
    {
        _toasts.Add((error, name, message));
        if (_inBatch || _toastFlushPending) return;
        _toastFlushPending = true;
        _ = FlushToastsLaterAsync();
    }

    private async Task FlushToastsLaterAsync()
    {
        try
        {
            await Task.Delay(ToastWindow, _time, _disposedToken);
        }
        catch (OperationCanceledException)
        {
            return;   // The page is gone.
        }
        _toastFlushPending = false;
        FlushToasts();
    }

    private void FlushToasts()
    {
        if (_disposed) return;
        foreach (var group in _toasts.GroupBy(t => (t.Error, t.Message)))
        {
            var names = group.Select(t => t.Name).Distinct()
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            string who = names.Count == 1 ? names[0] : $"{string.Join(", ", names[..^1])} and {names[^1]}";
            (group.Key.Error ? _toastError : _toastInfo)(who, group.Key.Message);
        }
        _toasts.Clear();
    }

    /// <summary>Pushes one chart layer to JS; a JS refusal throws for the
    /// loop to retry.</summary>
    private async Task AddLayerAsync(SignalkChart chart)
    {
        var tileUrl = chart.GetTileUrl()!;
        // The upscale levels (master flag * configured levels * the chart's
        // own AllowUpscale opt-out), 0 for none. The built-in OSM +
        // OpenSeaMap charts disable AllowUpscale because their upscaled tiles
        // arriving a frame after a SK chart's GPU upscale looked like the
        // basemap was loading on top of the chart - helm reported the visual
        // flicker as confusing during a close-quarters zoom.
        int upscale = chart.AllowUpscale
            ? ChartUpscale.Effective(_display.ChartUpscaleEnabled, _display.ChartUpscaleLevels)
            : 0;
        // Sanity-clamp MinZoom / MaxZoom: a hostile or buggy SK
        // chart provider sending negative or zero values would
        // render nothing and make the calibrator's floor misfire.
        // Force a positive int with a sane default.
        // The vector base map's descriptor is Ona's own and starts at 0.
        int safeMin = chart.MinZoom is int mn && (mn > 0 || chart.HasVectorStyle) ? mn : 1;
        int safeMax = chart.MaxZoom is int mx and > 0 ? mx : 18;
        // Attribution lands in the chart's credit line which uses innerHTML -
        // a SK chart provider is an in-scope trust boundary, so untrusted
        // values are HTML-escaped here. Only the built-in OSM + OpenSeaMap
        // entries (synthesised in BuiltInCharts.cs) ship
        // IsTrustedAttribution=true and pass through with their clickable
        // ODbL / CC-BY-SA links intact.
        string safeAttribution = AttributionSanitizer.Sanitize(chart.Attribution, chart.IsTrustedAttribution);
        // chart.Opacity is only the initial value: ChartStack
        // sets the final opacity in the same call (base-chart
        // ramp, overlays always 1.0).
        await _overlaysJs.AddChartLayerAsync(
            chart.Identifier, tileUrl, safeMin, safeMax,
            chart.Opacity, chart.Bounds, upscale, safeAttribution, chart.IsOverlay,
            chart.HasVectorStyle ? OsmBaseStyle.Id : null);
    }

    /// <summary>Saves the draw order and offers it to JS through
    /// <see cref="PushOrderIfQuietAsync"/>, which pushes only if it changes
    /// the drawn stack and no loop or batch is still running (they push
    /// when they end). Covers every save: a reorder, and order slots that
    /// land after the layers' adds answered (seeding, slow storage).</summary>
    private async Task SaveOrderAsync(IEnumerable<string> order)
    {
        if (_disposed) return;
        await _settings.SetChartOrderAsync(order);
        OnChartOrderChanged?.Invoke();
        await PushOrderIfQuietAsync();
    }

    /// <summary>
    /// Moves a chart up (-1) or down (+1) in the draw stack. "Up" in
    /// the UI means earlier in the displayed Charts list; the JS
    /// side re-applies z-index from the new order so the visual
    /// stack matches.
    /// </summary>
    public async Task ReorderAsync(SignalkChart chart, int direction)
    {
        var order = _settings.ChartOrder.ToList();

        // Defensive: ensure EVERY currently-enabled chart is
        // represented in the order list before we reorder. Without
        // this, a stale stored ChartOrder that lists only some of the
        // enabled charts can leave a neighbour missing, so the
        // bounds check `swapWith >= order.Count` returns and the
        // user sees nothing happen.
        foreach (var drawnId in DrawnInCatalogOrder())
        {
            if (!order.Contains(drawnId)) order.Add(drawnId);
        }
        if (!order.Contains(chart.Identifier)) order.Add(chart.Identifier);

        int idx = order.IndexOf(chart.Identifier);
        // UI convention: up = visually up in the panel list, which is
        // earlier in the displayed Charts order. Since Charts is
        // iterated in ChartOrder (the same list we're editing),
        // "earlier" = lower index. direction is -1 for up / +1 for
        // down, so swapWith is simply idx + direction - no flip.
        int swapWith = idx + direction;
        if (swapWith < 0 || swapWith >= order.Count) return;
        (order[idx], order[swapWith]) = (order[swapWith], order[idx]);

        // Pushed to JS on the one order path (once no loop is running), so
        // z-index on each layer matches.
        await SaveOrderAsync(order);
    }

    private IEnumerable<string> DrawnInCatalogOrder() =>
        _listedOrder.Where(_drawn.Contains)
            .Concat(_drawn.Where(id => !_listed.ContainsKey(id)).Order(StringComparer.Ordinal));

    /// <summary>
    /// Sorts the supplied chart list by
    /// <see cref="Settings.IChartSettings.ChartOrder"/>. Charts listed in the
    /// order come first (by index); unseen charts append in the
    /// supplied order. Pure - the page assigns the result back to
    /// its own field. Called from <see cref="OnChartOrderChanged"/>
    /// hook.
    /// </summary>
    public List<SignalkChart> ApplyOrder(IEnumerable<SignalkChart> charts)
    {
        var order = _settings.ChartOrder;
        if (order.Count == 0) return charts.ToList();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < order.Count; i++) index[order[i]] = i;
        return charts
            .OrderBy(c => index.TryGetValue(c.Identifier, out var i) ? i : int.MaxValue)
            .ToList();
    }
}
