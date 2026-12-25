using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Models;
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
/// their reserved ids). Applied state is what the chart has: one descriptor per
/// drawn layer. Taps, restores, seeding and list changes only change
/// desired state, bring the layers of the ids they touched in line, and
/// persist it. Settings are only ever written from desired state, and a
/// failed layer never changes it, so no outcome is saved over a
/// choice.</para>
///
/// <para>A layer that throws is logged and toasted once, and the other
/// charts go on. The calls are synchronous, so the same one again would
/// fail again: only a tap, or a list that asks for something else
/// (another descriptor, the chart gone and back), tries it once more. A
/// draw order that throws is likewise sent again only once there is a new
/// order or a new layer.</para>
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
/// WMS, ...): switching one on is refused with a toast and changes no
/// desired state, so it never gets a chip, an order slot or a saved id; a
/// raster tile layer would draw it blank without an error. A saved id whose chart the list
/// describes as one is skipped quietly and stays saved, so a later
/// descriptor (or classifier) that can be drawn brings it back.</para>
///
/// <para>One reference map: the vector base map and the built-in
/// OpenStreetMap show the same, and the raster one would cover the other. So
/// while the vector map is drawn it takes the raster one's place, whose
/// choice stays saved and which comes back with the vector map off, unlisted,
/// without tiles or failed. The one that leaves stays on the chart until the
/// other covers the view. Switching the raster one on switches the vector
/// map off, one still waiting for its tile address too, which would else
/// replace it later.</para>
///
/// <para>Lifecycle: instantiated by Map.razor in <c>OnAfterRenderAsync</c>
/// once the chart engine has opened. The settings must be
/// initialised before construction (<c>SettingsBootstrap</c> loads them
/// before the first render): the constructor reads the wanted set and
/// the quick bar. After <see cref="MarkDisposed"/> no layer changes and
/// nothing is persisted.</para>
///
/// <para>Threading: Blazor WASM is single-threaded; every continuation
/// runs on the one WASM thread. The layers change without an await; calls
/// interleave only while the settings are saved, and nothing here is
/// thread-safe.</para>
/// </summary>
public sealed class ChartLayerController
{
    private readonly IMapLayerSource _map;
    private readonly IChartSettings _settings;
    private readonly IMapDisplaySettings _display;
    private readonly ILogger<ChartLayerController> _logger;
    private readonly Action<string, string> _toastError;       // (chart names, message)
    private readonly Action<string, string> _toastInfo;        // (chart names, message)
    private readonly Action<bool> _vectorBaseWanted;

    // Desired state.
    private readonly HashSet<string> _wanted = new(StringComparer.Ordinal);
    private readonly HashSet<string> _quickBar = new(StringComparer.Ordinal);
    /// <summary>Latest descriptor per listed id.</summary>
    private Dictionary<string, SignalkChart> _listed = new(StringComparer.Ordinal);
    /// <summary>The listed ids in catalog order. Code that walks charts in
    /// an order that shows (order slots, the reorder padding, which layer
    /// is added first) walks this, not the saved set, which walks in the
    /// order the helm switched charts on.</summary>
    private List<string> _listedOrder = [];
    /// <summary>Ids switched on or restored that still need an order slot.</summary>
    private readonly HashSet<string> _needOrderSlot = new(StringComparer.Ordinal);

    // Applied state.
    private readonly Dictionary<string, SignalkChart> _applied = new(StringComparer.Ordinal);
    private readonly HashSet<string> _drawn = new(StringComparer.Ordinal);
    /// <summary>What a layer could not be brought to: the chart its last
    /// call was for, null when it was to go.</summary>
    private readonly Dictionary<string, SignalkChart?> _failed = new(StringComparer.Ordinal);
    /// <summary>A layer was added since the last order push the engine took.</summary>
    private bool _addedSincePush;
    /// <summary>The drawn charts in the order last pushed.</summary>
    private List<string> _pushedStack = [];
    /// <summary>The saved order whose push failed, until another push is
    /// taken or a layer is added.</summary>
    private string[]? _failedOrder;
    private readonly List<(bool Error, string Name, string Message)> _toasts = [];
    private bool _haveList;
    private bool _disposed;
    /// <summary><see cref="SavedNotDrawn"/>, built on the first read after
    /// the wanted set or the list changed.</summary>
    private List<SavedChart>? _savedNotDrawn;

    /// <summary>Chart ids drawn on the map. Bound directly
    /// into LayersPanel (which expects a <see cref="HashSet{T}"/>) and
    /// the quick-bar chips. Callers must NOT mutate from outside; the
    /// controller owns the lifecycle.</summary>
    public HashSet<string> EnabledCharts => _drawn;

    /// <summary>User-curated quick-bar set, loaded from the settings on
    /// construction. Same binding rationale + caveat as
    /// <see cref="EnabledCharts"/>.</summary>
    public HashSet<string> QuickBarCharts => _quickBar;

    /// <summary>
    /// Saved chart choices that can't be drawn now, for the Layers panel's
    /// "saved, not drawn" rows: the list doesn't carry the chart (server
    /// down, chart deleted), gives it no tile URL, or describes a kind Ona
    /// can't draw. Listed ones first, in catalog order, then the rest by
    /// id. Empty until the first list arrives, while every saved chart is
    /// still unlisted. A chart whose layer failed is not here: its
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

    /// <param name="vectorBaseWanted">Told whether the vector base map is
    /// wanted, before the choice is saved (<see cref="VectorBaseMap.SetWanted"/>).
    /// The same may be told again.</param>
    public ChartLayerController(
        IMapLayerSource map,
        IChartSettings settings,
        IMapDisplaySettings display,
        ILogger<ChartLayerController> logger,
        Action<string, string> toastError,
        Action<string, string> toastInfo,
        Action<bool> vectorBaseWanted)
    {
        _map = map ?? throw new ArgumentNullException(nameof(map));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _display = display ?? throw new ArgumentNullException(nameof(display));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _toastError = toastError ?? throw new ArgumentNullException(nameof(toastError));
        _toastInfo = toastInfo ?? throw new ArgumentNullException(nameof(toastInfo));
        _vectorBaseWanted = vectorBaseWanted ?? throw new ArgumentNullException(nameof(vectorBaseWanted));
        _wanted.UnionWith(_settings.EnabledChartIds);
        _quickBar.UnionWith(_settings.QuickBarChartIds);
    }

    /// <summary>The owning page is gone: no layer changes and nothing is
    /// persisted any more (the closed chart takes every call silently, so
    /// "drawn" no longer means anything).</summary>
    public void MarkDisposed() => _disposed = true;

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
            Reconcile(touched);
        });
        return PersistAsync();
    }

    /// <summary>
    /// Switches charts on (taps): wanted, with a chip and an order slot,
    /// drawn and persisted. A chart Ona can't draw is refused with a toast
    /// (one per message, naming every chart the call refused) and changes
    /// nothing.
    /// </summary>
    public Task EnableAsync(IEnumerable<SignalkChart> charts)
    {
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
            var touched = Want(drawable);
            if (touched.Contains(BuiltInCharts.OsmIdentifier) && !touched.Contains(BuiltInCharts.OsmVectorIdentifier)
                && _wanted.Remove(BuiltInCharts.OsmVectorIdentifier))
            {
                _savedNotDrawn = null;
                touched.Add(BuiltInCharts.OsmVectorIdentifier);
            }
            Reconcile(touched);
        });
        return PersistAsync();
    }

    /// <summary>
    /// Toggles a chart on (<see cref="EnableAsync"/>, which refuses a chart
    /// Ona can't draw) or off. Off is the helm's explicit choice and the
    /// way a chart leaves the wanted set; it is saved whatever becomes of
    /// the layer, and never refused.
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
    /// choice is saved (a layer that failed is drawn from it on the next
    /// visit). Runs once in a device's history: re-seeding whenever the
    /// saved set is empty would undo the helm's choice to switch every
    /// chart off (common with offline tiles). Not marked done without a
    /// list (none fetched yet) or once the page is gone (nothing was saved,
    /// or the choice was saved but not marked: the next visit seeds the same
    /// charts again, which changes nothing).
    /// <para>Only the built-ins are listed when the server is offline,
    /// refuses the read or has not finished scanning its charts, so no
    /// Signal K "seamap" chart is seeded: seeding is a one-time default,
    /// and enabling charts that turn up later would override whatever the
    /// helm picked meanwhile.</para>
    /// </summary>
    public async Task SeedDefaultsOnceAsync(IReadOnlyList<SignalkChart> listed)
    {
        if (_settings.ChartsSeeded || _disposed || listed.Count == 0) return;
        InBatch(() => Reconcile(Want(listed.Where(IsSeedDefault))));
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

    private Task DisableAsync(SignalkChart chart) => ForgetAsync(chart.Identifier);

    private Task ForgetAsync(string id)
    {
        if (_wanted.Remove(id)) _savedNotDrawn = null;
        _failed.Remove(id);
        InBatch(() => Reconcile([id]));
        return PersistAsync();
    }

    /// <summary>Marks charts wanted, with a chip and an order slot; one
    /// that failed is tried again.</summary>
    private List<string> Want(IEnumerable<SignalkChart> charts)
    {
        var ids = new List<string>();
        foreach (var chart in charts)
        {
            Know(chart);
            if (_wanted.Add(chart.Identifier)) _savedNotDrawn = null;
            Adopt(chart.Identifier);
            _failed.Remove(chart.Identifier);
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

    /// <summary>Runs a call's changes, then shows one toast per message,
    /// naming every chart it is about.</summary>
    private void InBatch(Action change)
    {
        change();
        ShowToasts();
    }

    /// <summary>Saves desired state, then sends the engine the order that
    /// is saved by then, a new chart's slot included.</summary>
    private async Task PersistAsync()
    {
        await SaveChoiceAsync();
        PushOrder();
    }

    /// <summary>Writes whatever part of desired state differs from the
    /// saved one, and tells whether the vector base map is wanted: every
    /// change of the wanted set comes through here. Every write takes the
    /// current desired state, so writes overlapping at their awaits still
    /// end with the latest choice.</summary>
    private async Task SaveChoiceAsync()
    {
        if (_disposed) return;
        _vectorBaseWanted(_wanted.Contains(BuiltInCharts.OsmVectorIdentifier));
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

    private void Reconcile(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            if (OtherBase(id) is null)
            {
                Reconcile(id);
                continue;
            }
            // Whether the vector one is drawn decides about the raster one.
            Reconcile(BuiltInCharts.OsmVectorIdentifier);
            Reconcile(BuiltInCharts.OsmIdentifier);
        }
    }

    /// <summary>The base map that takes the place of base map
    /// <paramref name="id"/>; null for any other chart.</summary>
    private static string? OtherBase(string id) => id switch
    {
        BuiltInCharts.OsmIdentifier => BuiltInCharts.OsmVectorIdentifier,
        BuiltInCharts.OsmVectorIdentifier => BuiltInCharts.OsmIdentifier,
        _ => null,
    };

    /// <summary>The vector base map to draw; null for none.</summary>
    private SignalkChart? VectorBaseTarget =>
        Target(BuiltInCharts.OsmVectorIdentifier) is { HasVectorStyle: true } chart ? chart : null;

    /// <summary>The vector base map is drawn in the raster one's place.</summary>
    private bool VectorBaseTakesOver =>
        VectorBaseTarget is not null && _applied.ContainsKey(BuiltInCharts.OsmVectorIdentifier);

    private SignalkChart? Target(string id) =>
        id == BuiltInCharts.OsmIdentifier && VectorBaseTakesOver ? null
        : _wanted.Contains(id) && _listed.TryGetValue(id, out var chart)
            && chart.IsRenderable && chart.GetTileUrl() is not null
            ? chart
            : null;

    private bool InLine(string id) => SameTarget(Target(id), _applied.GetValueOrDefault(id));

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
        foreach (var id in _wanted)
            if (!_listed.ContainsKey(id))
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
    /// Adds, removes or rebuilds the layer until it matches desired state (the
    /// engine keys layers by id, so a rebuild removes first). A call that
    /// throws ends it: nothing it throws may reach Blazor's error UI or keep
    /// the other charts from the map.
    /// </summary>
    private void Reconcile(string id)
    {
        while (!_disposed && !InLine(id))
        {
            var target = Target(id);
            if (_failed.TryGetValue(id, out var failed) && SameTarget(target, failed)) break;
            var shown = _applied.GetValueOrDefault(id);
            try
            {
                if (shown is null)
                {
                    AddLayer(target!);
                    _applied[id] = target!;
                    _addedSincePush = true;
                    _failedOrder = null;
                }
                else
                {
                    _map.Layers.Charts.RemoveChartLayer(id, coveredBy: OtherBase(id));
                    _applied.Remove(id);
                }
            }
            catch (Exception ex)
            {
                _failed[id] = target;
                var (verb, hint) = (shown, target) switch
                {
                    (null, _) => ("enable", "tap the chip to try again"),
                    (_, null) => ("disable", "it stays drawn; switch it off again to retry"),
                    _ => ("update", "the old one stays drawn; switch it off and on to retry"),
                };
                _logger.LogHandledError($"Chart {id}: could not {verb} its layer", ex);
                Report(error: true, (target ?? shown)!.Name, $"could not {verb} ({ex.Message}); {hint}");
                break;
            }
        }
        if (InLine(id)) _failed.Remove(id);
        if (_applied.ContainsKey(id)) _drawn.Add(id);
        else _drawn.Remove(id);
    }

    /// <summary>
    /// Sends the engine the draw order when a layer was added since the last push
    /// (every new layer lands on top: a chart re-enabled from the middle of
    /// the order, the server's charts after the built-ins) or when the saved
    /// order now ranks the drawn charts differently (a reorder).
    /// </summary>
    private void PushOrder()
    {
        if (_disposed) return;
        string[] order = [.. _settings.ChartOrder];
        var stack = order.Where(_applied.ContainsKey).ToList();
        if (!_addedSincePush && stack.SequenceEqual(_pushedStack.Where(_applied.ContainsKey))) return;
        if (_failedOrder is not null && _failedOrder.SequenceEqual(order)) return;
        try
        {
            _map.Layers.Charts.SetChartLayerOrder(order);
            _addedSincePush = false;
            _pushedStack = stack;
            _failedOrder = null;
        }
        catch (Exception ex)
        {
            _failedOrder = order;
            _logger.LogHandledError("Could not apply the draw order of the charts", ex);
            _toastError("stack", $"could not apply the draw order ({ex.Message})");
        }
    }

    private static bool SameTarget(SignalkChart? a, SignalkChart? b) =>
        a is null ? b is null : b is not null && ChartListMerge.SameChart(a, b);

    /// <summary>Queues a toast for the end of the batch.</summary>
    private void Report(bool error, string name, string message) => _toasts.Add((error, name, message));

    private void ShowToasts()
    {
        foreach (var group in _toasts.GroupBy(t => (t.Error, t.Message)))
        {
            var names = group.Select(t => t.Name).Distinct()
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            string who = names.Count == 1 ? names[0] : $"{string.Join(", ", names[..^1])} and {names[^1]}";
            (group.Key.Error ? _toastError : _toastInfo)(who, group.Key.Message);
        }
        _toasts.Clear();
    }

    private void AddLayer(SignalkChart chart)
    {
        var tileUrl = chart.GetTileUrl()!;
        // The upscale levels (master flag * configured levels * the chart's
        // own AllowUpscale opt-out, which says why the built-in ones have
        // it), 0 for none.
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
        _map.Layers.Charts.AddChartLayer(new ChartSource(chart.Identifier, tileUrl, safeMin, safeMax,
            chart.Bounds, upscale, safeAttribution, chart.IsOverlay,
            chart.HasVectorStyle ? OsmBaseStyle.Id : null));
    }

    private async Task SaveOrderAsync(IEnumerable<string> order)
    {
        if (_disposed) return;
        await _settings.SetChartOrderAsync(order);
        OnChartOrderChanged?.Invoke();
    }

    /// <summary>
    /// Moves a chart up (-1) or down (+1) in the draw stack. "Up" in
    /// the UI means earlier in the displayed Charts list, drawn
    /// further up.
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

        await SaveOrderAsync(order);
        PushOrder();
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
