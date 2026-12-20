using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Owns the chart-tile-layer lifecycle: drawn set, quick-bar
/// membership set, draw-order maintenance, and the JS interop pushes
/// for add/remove/reorder. Decouples the helm-driven decisions
/// (which charts are on, in what order, in the quick bar) from the
/// page's view-model concerns (caching the filtered list, paging
/// re-renders).
///
/// The saved enabled set (<see cref="IChartSettings.EnabledChartIds"/>)
/// is the helm's choice and the only record of it; <see cref="EnabledCharts"/>
/// is the part of it drawn right now. A saved chart the server doesn't
/// list (server not up yet at boot, chart provider unmounted) stays
/// saved until the helm switches it off, and <see cref="RestoreAsync"/>
/// draws it once a later list carries it. Ids of charts deleted from
/// the server stay saved too: a list without them can't be told apart
/// from a charts plugin still scanning its MBTiles, so pruning on it
/// would drop charts that are about to appear.
///
/// Lifecycle: instantiated by Map.razor in <c>OnAfterRenderAsync</c>
/// once the JS module reference is available. The settings must be
/// initialised before construction (<c>SettingsBootstrap</c> loads
/// them before the first render), because the constructor loads the
/// quick bar from them. <see cref="MarkDisposed"/> goes with the JS
/// wrapper's: a call still in flight then persists nothing.
///
/// Threading: Blazor WASM is single-threaded; the controller assumes
/// every public call runs on the renderer's synchronisation context.
/// Calls may still interleave at their awaits (a tap while a restore
/// is adding layers), which <see cref="ConvergeAsync"/> allows for.
/// </summary>
public sealed class ChartLayerController
{
    private readonly IMapOverlaysJs _overlaysJs;
    private readonly IChartSettings _settings;
    private readonly IMapDisplaySettings _display;
    private readonly Action<string, string> _toastError;       // (chart name, message)

    private readonly HashSet<string> _enabled = new(StringComparer.Ordinal);
    private readonly HashSet<string> _quickBar = new(StringComparer.Ordinal);
    /// <summary>Ids with a JS add or remove awaiting its answer, mapped
    /// to the latest on / off the helm asked for meanwhile. The call in
    /// flight owns the layer and brings it to that state when JS
    /// answers (<see cref="ConvergeAsync"/>).</summary>
    private readonly Dictionary<string, bool> _pending = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>Chart ids drawn on the map right now. Bound directly
    /// into LayersPanel (which expects a <see cref="HashSet{T}"/>) and
    /// the quick-bar chips. Callers must NOT mutate from outside; the
    /// controller owns the lifecycle.</summary>
    public HashSet<string> EnabledCharts => _enabled;

    /// <summary>User-curated quick-bar set, loaded from the settings on
    /// construction. Same binding rationale + caveat as
    /// <see cref="EnabledCharts"/>.</summary>
    public HashSet<string> QuickBarCharts => _quickBar;

    /// <summary>Bumps on every change to <see cref="QuickBarCharts"/>, so
    /// a renderer can cache what it derives from the set.</summary>
    public int QuickBarVersion { get; private set; }

    /// <summary>Optional hook invoked when the chart order or
    /// availability set changes. The page uses it to re-sort
    /// <c>availableCharts</c> via <see cref="ApplyOrder"/> and flush
    /// its filtered-layers cache.</summary>
    public Action? OnChartOrderChanged { get; set; }

    public ChartLayerController(
        IMapOverlaysJs overlaysJs,
        IChartSettings settings,
        IMapDisplaySettings display,
        Action<string, string> toastError)
    {
        _overlaysJs = overlaysJs ?? throw new ArgumentNullException(nameof(overlaysJs));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _display = display ?? throw new ArgumentNullException(nameof(display));
        _toastError = toastError ?? throw new ArgumentNullException(nameof(toastError));
        // Every quick-bar write starts from the saved members, including
        // those the current chart list lacks.
        _quickBar.UnionWith(_settings.QuickBarChartIds);
    }

    /// <summary>The owning page is gone: calls still in flight finish
    /// without writing settings (the JS wrapper answers every call
    /// silently by then, so "drawn" no longer means anything).</summary>
    public void MarkDisposed() => _disposed = true;

    /// <summary>
    /// Draws every saved chart that <paramref name="listed"/> carries
    /// and isn't drawn yet, then re-applies the saved draw order. The
    /// page calls it with each chart list it gets (on load, and again
    /// when the server comes back); saved charts the list lacks stay
    /// saved for a later call. Restoring doesn't change the helm's
    /// choice, so the enabled set isn't written; the draw order and the
    /// quick bar are written at most once each, for charts they didn't
    /// hold yet.
    /// </summary>
    public async Task RestoreAsync(IEnumerable<SignalkChart> listed)
    {
        var drawn = new List<string>();
        foreach (var chart in listed)
        {
            if (_disposed) break;
            var id = chart.Identifier;
            // A chart with a call in flight is that call's to finish.
            if (!IsSavedButNotDrawn(id) || _pending.ContainsKey(id)) continue;
            if (await ConvergeAsync(chart, on: true)) drawn.Add(id);
        }
        if (drawn.Count == 0) return;
        await SettleDrawnAsync(drawn);
    }

    /// <summary>
    /// Switches charts on and saves them: at most one write each of the
    /// enabled set, the draw order and the quick bar for the whole batch
    /// (first-run seeding passes several), then re-applies the saved
    /// draw order. A chart whose layer JS rejects is toasted and not
    /// saved. A chart with a call in flight (a restore adding it, an off
    /// still removing it) is left to that call, which ends with the layer
    /// on, and saved with the batch; JS is not asked twice. The save
    /// leaves out any chart the helm switched off again meanwhile.
    /// </summary>
    public async Task EnableAsync(IEnumerable<SignalkChart> charts)
    {
        var drawn = new List<string>();
        var chosen = new List<string>();
        foreach (var chart in charts)
        {
            if (_disposed) break;
            var id = chart.Identifier;
            if (_pending.ContainsKey(id))
            {
                _pending[id] = true;
                chosen.Add(id);
                continue;
            }
            bool wasDrawn = _enabled.Contains(id);
            if (!await ConvergeAsync(chart, on: true)) continue;
            chosen.Add(id);
            if (!wasDrawn) drawn.Add(id);
        }
        if (drawn.Count > 0) await SettleDrawnAsync(drawn);
        // The save follows the helm's wish as it stands now: an off
        // during the settle above already took the layer down and must
        // not be undone here.
        chosen.RemoveAll(id => !IsOnOrComingOn(id));
        // A chart saved but not drawn (its layer failed earlier) is
        // already in the saved set.
        if (chosen.TrueForAll(_settings.EnabledChartIds.Contains)) return;
        await SaveEnabledAsync([.. _settings.EnabledChartIds.Union(chosen, StringComparer.Ordinal)]);
    }

    /// <summary>
    /// Toggles a chart layer on (<see cref="EnableAsync"/>) or off. Off
    /// is the helm's explicit choice and the only way a chart leaves the
    /// saved set, whether it is drawn or not.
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
    /// and a separate quick-bar tap isn't required.
    /// </summary>
    public async Task ToggleQuickBarAsync(SignalkChart chart, bool inQuickBar)
    {
        var id = chart.Identifier;
        if (inQuickBar)
        {
            if (_quickBar.Add(id)) QuickBarVersion++;
            await EnableAsync([chart]);
        }
        else
        {
            if (_quickBar.Remove(id)) QuickBarVersion++;
            await DisableAsync(chart);
        }
        await SaveQuickBarAsync();
    }

    private bool IsSavedButNotDrawn(string id) =>
        _settings.EnabledChartIds.Contains(id) && !_enabled.Contains(id);

    /// <summary>Drawn, or a call in flight is bringing it on.</summary>
    private bool IsOnOrComingOn(string id) =>
        _enabled.Contains(id) || (_pending.TryGetValue(id, out bool on) && on);

    /// <summary>
    /// Adds or removes the chart's layer until it matches the latest on /
    /// off the helm asked for, one JS call at a time, and returns
    /// whether the chart ends drawn. Callers start it only for a chart
    /// without a call in flight; a tap meanwhile updates
    /// <see cref="_pending"/> instead of calling JS itself, so a tick and
    /// an untick within one JS round-trip (either order) end in the
    /// state of the later tap. A JS refusal stops it where it is; it is
    /// toasted unless the helm has meanwhile asked for the state the
    /// layer is in anyway (an add failing after an untick is no news).
    /// </summary>
    private async Task<bool> ConvergeAsync(SignalkChart chart, bool on)
    {
        var id = chart.Identifier;
        bool drawn = _enabled.Contains(id);
        _pending[id] = on;
        try
        {
            while (_pending[id] != drawn)
            {
                bool target = _pending[id];
                try
                {
                    if (target) { if (!await AddLayerAsync(chart)) break; }
                    else await _overlaysJs.RemoveChartLayerAsync(id);
                }
                catch (Microsoft.JSInterop.JSException ex)
                {
                    // A JS-side regression (wrong object shape, missing
                    // layer type, etc.) must not bubble into Blazor's
                    // error UI and freeze the render pass. Toast, stay
                    // alive.
                    if (_pending[id] != drawn)
                        _toastError(chart.Name, $"could not {(target ? "enable" : "disable")} ({ex.Message})");
                    break;
                }
                drawn = target;
            }
        }
        finally
        {
            _pending.Remove(id);
        }
        if (drawn) _enabled.Add(id);
        else _enabled.Remove(id);
        return drawn;
    }

    /// <summary>Pushes one chart layer to JS. False when the chart has
    /// no tile URL; a JS refusal throws for <see cref="ConvergeAsync"/>
    /// to report.</summary>
    private async Task<bool> AddLayerAsync(SignalkChart chart)
    {
        var tileUrl = chart.GetTileUrl();
        if (tileUrl is null) return false;
        // Upscale levels resolved here (master flag * configured
        // levels * the chart's own AllowUpscale opt-out) so
        // the JS side stays a thin renderer; the decorator
        // no-ops on 0. The built-in OSM + OpenSeaMap charts
        // disable AllowUpscale because their upscaled tiles
        // arriving a frame after a SK chart's GPU upscale
        // looked like the basemap was loading on top of the
        // chart - helm reported the visual flicker as
        // confusing during a close-quarters zoom.
        int upscale = chart.AllowUpscale
            ? OnaPlotter.Utilities.ChartUpscale.Effective(
                _display.ChartUpscaleEnabled, _display.ChartUpscaleLevels)
            : 0;
        // Sanity-clamp MinZoom / MaxZoom: a hostile or buggy SK
        // chart provider sending negative or zero values would
        // pass the null-coalescing fallback (which only catches
        // null) and reach the JS layer where the `|| 18` falsy
        // idiom doesn't catch negatives either; the layer would
        // render nothing and the calibrator's floor would
        // misfire. Force a positive int with a sane default
        // before crossing the JS boundary.
        int safeMin = chart.MinZoom is int mn and > 0 ? mn : 1;
        int safeMax = chart.MaxZoom is int mx and > 0 ? mx : 18;
        // Attribution lands in Leaflet's AttributionControl
        // which uses innerHTML - a SK chart provider is an
        // in-scope trust boundary, so untrusted values are
        // HTML-escaped here. Only the built-in OSM + OpenSeaMap
        // entries (synthesised in BuiltInCharts.cs) ship
        // IsTrustedAttribution=true and pass through with
        // their clickable ODbL / CC-BY-SA links intact.
        string safeAttribution = OnaPlotter.Utilities.AttributionSanitizer.Sanitize(
            chart.Attribution, chart.IsTrustedAttribution);
        // chart.Opacity is only the initial value: chartStack.js
        // sets the final opacity in the same JS call (base-chart
        // ramp, overlays always 1.0).
        await _overlaysJs.AddChartLayerAsync(
            chart.Identifier, tileUrl, safeMin, safeMax,
            chart.Opacity, chart.Bounds, upscale, safeAttribution, chart.IsOverlay);
        return true;
    }

    /// <summary>
    /// Finishes a batch that drew charts (restore and every enable path
    /// share it): gives the new charts a place in the draw order and the
    /// quick bar, one write each for the whole batch, then pushes the
    /// saved order to JS. Appending puts a chart never ordered before at
    /// the top of the stack and gives the reorder arrows something to
    /// move; the quick-bar chip lets the helm hide an auto-enabled chart
    /// (first-run seeding, restore) again. The push is needed because JS
    /// stacks every new layer on top: a chart re-enabled from the middle
    /// of the order, or the server's charts restored after the
    /// built-ins, would otherwise cover what the helm's order puts above
    /// them.
    /// </summary>
    private async Task SettleDrawnAsync(List<string> drawn)
    {
        await AdoptAsync(drawn);
        if (_disposed) return;
        try
        {
            await _overlaysJs.SetChartLayerOrderAsync([.. _settings.ChartOrder]);
        }
        catch (Microsoft.JSInterop.JSException ex)
        {
            _toastError("stack", $"could not restore the draw order ({ex.Message})");
        }
    }

    private async Task AdoptAsync(List<string> drawn)
    {
        // Both sets change before the first await, so an untick landing
        // during the writes edits the quick bar after this, not before.
        var ordered = new HashSet<string>(_settings.ChartOrder, StringComparer.Ordinal);
        var appended = new List<string>();
        foreach (var id in drawn)
            if (ordered.Add(id)) appended.Add(id);
        int quickBarCount = _quickBar.Count;
        _quickBar.UnionWith(drawn);
        bool quickBarChanged = _quickBar.Count != quickBarCount;
        if (quickBarChanged) QuickBarVersion++;

        if (appended.Count > 0)
            await SaveOrderAsync([.. _settings.ChartOrder, .. appended]);
        if (quickBarChanged)
            await SaveQuickBarAsync();
    }

    /// <summary>Switches a chart off and drops it from the saved set. With
    /// a call in flight (the chart is still being added, say) the off is
    /// handed to that call, which removes the layer once JS answers; the
    /// saved set changes now either way. The chart ends drawn when the
    /// helm tapped it on again while the remove was out (that tap saved
    /// it), or when JS refuses the remove (toasted); either way the
    /// layer may have been re-added on top, so the saved order is pushed
    /// again.</summary>
    private async Task DisableAsync(SignalkChart chart)
    {
        if (_pending.ContainsKey(chart.Identifier))
            _pending[chart.Identifier] = false;
        else if (await ConvergeAsync(chart, on: false))
        {
            await SettleDrawnAsync([chart.Identifier]);
            return;
        }
        var saved = new HashSet<string>(_settings.EnabledChartIds, StringComparer.Ordinal);
        if (saved.Remove(chart.Identifier))
            await SaveEnabledAsync(saved);
    }

    // Every settings write goes through these, so nothing is persisted
    // once the owning page is gone.

    private Task SaveEnabledAsync(IEnumerable<string> ids) =>
        _disposed ? Task.CompletedTask : _settings.SetEnabledChartsAsync(ids);

    private Task SaveQuickBarAsync() =>
        _disposed ? Task.CompletedTask : _settings.SetQuickBarChartsAsync(_quickBar);

    private async Task SaveOrderAsync(IEnumerable<string> order)
    {
        if (_disposed) return;
        await _settings.SetChartOrderAsync(order);
        OnChartOrderChanged?.Invoke();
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
        foreach (var enabledId in _enabled)
        {
            if (!order.Contains(enabledId)) order.Add(enabledId);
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

        // Push the new draw order to JS so z-index on each layer
        // matches. JS regressions are toasted so the helm sees a
        // failure rather than a silently-wedged UI.
        try
        {
            await _overlaysJs.SetChartLayerOrderAsync(order.ToArray());
        }
        catch (Microsoft.JSInterop.JSException ex)
        {
            _toastError(chart.Name, $"reorder failed ({ex.Message})");
        }
    }

    /// <summary>
    /// Sorts the supplied chart list by
    /// <see cref="IAppSettings.ChartOrder"/>. Charts listed in the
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
