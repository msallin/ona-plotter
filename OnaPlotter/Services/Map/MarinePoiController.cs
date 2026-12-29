using System.Collections.Immutable;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Pois;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Services.Map;

/// <summary>
/// One marine POI as the chart draws it, with the OSM tags the popup lists.
/// </summary>
/// <param name="Id">See <see cref="MarinePoi"/>.</param>
/// <param name="Category">Of all it is, the most specific one the helm
/// ticked.</param>
/// <param name="Lat">WGS-84 latitude.</param>
/// <param name="Lon">WGS-84 longitude.</param>
/// <param name="Name">Its OSM name, if it has one.</param>
/// <param name="Tags">OSM tags for the popup.</param>
public sealed record MarinePoiPayload(
    string Id,
    MarinePoiCategory Category,
    double Lat,
    double Lon,
    string? Name,
    IReadOnlyDictionary<string, string> Tags);

/// <summary>
/// Owns the OSM marine-POI overlay's runtime: the cache-first render
/// path, the Overpass fetch trigger on viewport change, and the
/// per-category enable mask threaded from <see cref="IMarinePoiSettings"/>.
///
/// <para><b>Lifecycle</b>. Instantiated by Map.razor in
/// <c>OnAfterRenderAsync</c> once the chart exists. Map.razor
/// calls <see cref="OnBoundsChangedAsync"/> from its existing
/// <c>OnMapBoundsChanged</c> and
/// <see cref="OnSettingsChangedAsync"/> from the
/// <see cref="IAppSettings.OnSettingsChanged"/> fan-out. <see cref="DisposeAsync"/>
/// runs on page tear-down.</para>
///
/// <para><b>Render model</b>. Cache is the source of truth for what's
/// drawn. On every viewport change:</para>
/// <list type="number">
///   <item><description>Render the cache-filtered union NOW (instant
///     paint of whatever we already know about the bbox).</description></item>
///   <item><description>If categories are enabled and the bbox is
///     plottable (zoom &gt;= MinZoom), kick a debounced background
///     fetch, unless the last one covers the bbox.</description></item>
///   <item><description>On fetch success, merge into the cache, which
///     drops what is no longer there, and re-render.</description></item>
/// </list>
/// <para>Offline path: step 1 still works, so the helm keeps seeing the
/// cached markers from prior visits; step 2 fails and is tried again on
/// the next viewport change.</para>
///
/// <para><b>Zoom gate</b>. Below <see cref="MinFetchZoom"/> the bbox
/// covers too much of the world for a useful Overpass call (a fetch
/// at z6 across a continent would either time out or saturate the
/// public endpoint). The cache still renders - we just skip new
/// fetches.</para>
/// </summary>
public sealed class MarinePoiController : IAsyncDisposable
{
    /// <summary>Below this zoom level we skip the Overpass fetch.
    /// z9 is roughly "regional view" - a few hundred km on a side -
    /// the largest bbox that still returns a useful result without
    /// timing out. Cache renders work at any zoom.</summary>
    public const int MinFetchZoom = 9;

    /// <summary>Per-tick debounce on viewport change. Long enough to
    /// coalesce a scroll-pinch sequence into one fetch, short enough
    /// that a deliberate pan + wait shows fresh markers without the
    /// helm noticing. Matches the Photon search-box debounce idea
    /// (rapid keystrokes collapse into one HTTP).</summary>
    public static readonly TimeSpan FetchDebounce = TimeSpan.FromMilliseconds(800);

    /// <summary>How much more than the viewport a fetch covers on each
    /// side, as a share of its span. The box is then as large as a view one
    /// zoom level out, so a view at <see cref="MinFetchZoom"/> gets none.</summary>
    private const double FetchMargin = 0.5;

    /// <summary>So long boxes that came back incomplete go without a margin.
    /// An overloaded server cuts answers short too, not only a box with too
    /// much in it.</summary>
    internal static readonly TimeSpan TooTallKept = TimeSpan.FromMinutes(10);

    private readonly IMarinePoiService _service;
    private readonly MarinePoiCache _cache;
    private readonly IMapLayerSource _map;
    private readonly IMarinePoiSettings _settings;
    private readonly ILogger<MarinePoiController> _logger;
    private readonly TimeProvider _time;

    // Last viewport seen. Updated on every OnBoundsChangedAsync; the
    // settings-change handler reads it to re-fetch with the same bbox
    // when the helm toggles a new category on.
    private double _west, _south, _east, _north;
    private double _zoom;
    private bool _hasViewport;

    // Ends the fetch under way, waiting out its debounce or on the wire:
    // the helm panned out of its box, another category, page unmounting.
    private CancellationTokenSource? _fetchCts;

    // What the fetch under way asks for, and what the last one brought in
    // full. The latter holds while the page lives: OSM changes slowly.
    private Coverage? _pending;
    private Coverage? _fetched;

    // A view was left to the fetch under way, which has it in its box.
    private bool _leftToPending;

    private bool _isDisposed;

    // The height in degrees of the smallest box with a margin that held more
    // than the provider or the cache could take, and when it did. One as tall
    // gets no margin for TooTallKept.
    private double _tooTall = double.PositiveInfinity;
    private long _tooTallAt;
    private ImmutableHashSet<MarinePoiCategory>? _enabled;
    private (bool Fuel, bool Marina, bool Harbour, bool Mooring,
        bool Slipway, bool Pier, bool Chandlery, bool DrinkingWater, bool PumpOut) _enabledFlags;

    public MarinePoiController(
        IMarinePoiService service,
        MarinePoiCache cache,
        IMapLayerSource map,
        IMarinePoiSettings settings,
        ILogger<MarinePoiController> logger,
        TimeProvider time)
    {
        _service = service;
        _cache = cache;
        _map = map;
        _settings = settings;
        _logger = logger;
        _time = time;
    }

    /// <summary>
    /// Master visible flag of the layer. The cache snapshot is always
    /// sent; the layer's flag decides whether it is drawn.
    /// <para>The overlay is on iff at least one category is enabled -
    /// helm hides the layer by unticking every category, no separate
    /// master toggle.</para>
    /// </summary>
    public bool AnyCategoryEnabled => GetEnabledCategories().Count > 0;

    /// <summary>
    /// Map page reports a new viewport. Cache-render immediately,
    /// then schedule a fetch.
    /// <para>Skips when the bbox is degenerate (NaN / infinity / zero
    /// area), as a container that isn't laid out yet would give;
    /// forwarding it would fire a useless Overpass call against a
    /// 0-area bbox and stamp the controller's viewport state with a
    /// non-renderable region. The next real moveend re-arms the
    /// pipeline.</para>
    /// </summary>
    public async Task OnBoundsChangedAsync(
        double west, double south, double east, double north, double zoom)
    {
        if (!IsBboxRenderable(west, south, east, north, zoom)) return;
        _west = west;
        _south = south;
        _east = east;
        _north = north;
        _zoom = zoom;
        _hasViewport = true;
        await RenderFromCacheAsync();
        ScheduleFetch();
    }

    /// <summary>
    /// Returns true when the bbox + zoom combination is something we
    /// can render against. Catches:
    /// <list type="bullet">
    ///   <item><description>NaN / infinity from a half-initialised
    ///     map.</description></item>
    ///   <item><description>Out-of-range latitudes.</description></item>
    ///   <item><description>Zero-area bboxes from before the map's
    ///     layout.</description></item>
    /// </list>
    /// A viewport across the antimeridian is fine, also with
    /// <c>west &gt; east</c>.
    /// </summary>
    internal static bool IsBboxRenderable(double west, double south, double east, double north, double zoom)
    {
        if (!double.IsFinite(west) || !double.IsFinite(south)
            || !double.IsFinite(east) || !double.IsFinite(north)
            || !double.IsFinite(zoom)) return false;
        if (south < -90 || north > 90) return false;
        // Lat span must be non-zero. Use a strict-greater test so a
        // bounds report with south==north (degenerate) is rejected.
        if (north <= south) return false;
        // Lon span: handle the antimeridian case where west > east
        // (the bbox wraps around). The "degenerate" case is
        // west == east AND not crossing - reject that. Crossing is
        // valid (rare but real for Pacific transits).
        if (west == east) return false;
        return true;
    }

    // The marine-POI flags the chart shows. OnSettingsChanged fires for ANY
    // setting (font size, night mode, ...); re-rendering, cancelling the
    // in-flight fetch and re-scheduling on every fire would be wasted work
    // when none of the marine-POI flags changed. Null after a push failed:
    // the next change then pushes whatever it is.
    private (bool Fuel, bool Marina, bool Harbour, bool Mooring,
        bool Slipway, bool Pier, bool Chandlery, bool DrinkingWater, bool PumpOut)?
        _flagsOnChart;

    private (bool Fuel, bool Marina, bool Harbour, bool Mooring,
        bool Slipway, bool Pier, bool Chandlery, bool DrinkingWater, bool PumpOut)
        SnapshotFlags() => (
            _settings.MarinePoiFuelEnabled,
            _settings.MarinePoiMarinaEnabled,
            _settings.MarinePoiHarbourEnabled,
            _settings.MarinePoiMooringEnabled,
            _settings.MarinePoiSlipwayEnabled,
            _settings.MarinePoiPierEnabled,
            _settings.MarinePoiChandleryEnabled,
            _settings.MarinePoiDrinkingWaterEnabled,
            _settings.MarinePoiPumpOutEnabled);

    /// <summary>
    /// Settings changed. Re-render the cache + schedule fetch ONLY
    /// when one of the marine-POI flags actually changed; an unrelated
    /// setting flip (font size, harbor mode, night mode, ...) is a
    /// no-op here. Called from <see cref="IAppSettings.OnSettingsChanged"/>.
    /// </summary>
    public async Task OnSettingsChangedAsync()
    {
        if (!_hasViewport) return;
        var current = SnapshotFlags();
        if (current == _flagsOnChart) return;
        // Before the push, for a change that arrives during it.
        _flagsOnChart = current;
        try
        {
            _map.Layers.MarinePoi.SetMarinePoisVisible(AnyCategoryEnabled);
            await RenderFromCacheAsync();
        }
        catch
        {
            _flagsOnChart = null;
            throw;
        }
        ScheduleFetch();
    }

    /// <summary>
    /// Once-on-init: push the persisted visibility flag so the
    /// layer's master gate is in sync from first paint, and seed the
    /// settings-change diff-cache so the first OnSettingsChanged tick
    /// after init doesn't false-trigger a re-render on a non-marine-POI
    /// flag change.
    /// </summary>
    public void Init()
    {
        var current = SnapshotFlags();
        _map.Layers.MarinePoi.SetMarinePoisVisible(AnyCategoryEnabled);
        _flagsOnChart = current;
    }

    /// <summary>Cancel any in-flight debounce / HTTP and tear down.</summary>
    public ValueTask DisposeAsync()
    {
        _isDisposed = true;
        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
        _fetchCts = null;
        _pending = null;
        return ValueTask.CompletedTask;
    }

    private async Task RenderFromCacheAsync()
    {
        var enabled = GetEnabledCategories();
        if (enabled.Count == 0)
        {
            // Nothing to show - push an empty list so any leftover
            // markers from a previous category-set drop off.
            _map.Layers.MarinePoi.SetMarinePois([]);
            return;
        }
        var pois = await _cache.QueryAsync(_south, _west, _north, _east, enabled);
        _map.Layers.MarinePoi.SetMarinePois(ToPayloads(pois, enabled));
    }

    /// <summary>
    /// Fetches the viewport and <see cref="FetchMargin"/> around it, unless
    /// the last fetch that succeeded, or the one under way, has it already.
    /// A chart that follows the boat reports a new viewport every quarter
    /// view and would otherwise query the public server each time.
    /// </summary>
    private void ScheduleFetch()
    {
        // The page may have left while the cache was read.
        if (_isDisposed) return;
        var enabled = GetEnabledCategories();
        if (enabled.Count > 0 && _zoom < MinFetchZoom) return;

        var view = new GeoBounds(_south, _west, _north, _east);
        if (enabled.Count > 0 && _pending?.Covers(view, enabled) == true)
        {
            _leftToPending = true;
            return;
        }

        _fetchCts?.Cancel();
        _fetchCts = null;
        _pending = null;
        _leftToPending = false;
        if (enabled.Count == 0 || _fetched?.Covers(view, enabled) == true) return;

        _fetchCts = new CancellationTokenSource();
        var box = WithMargin(view);
        if (_zoom < MinFetchZoom + 1 || IsTooTall(box)) box = view;
        _pending = new Coverage(box, enabled, HasMargin: box != view);
        _ = FetchAsync(_pending, _fetchCts.Token);
    }

    /// <summary>Fetches <paramref name="area"/> and draws what it brought.
    /// If that isn't all, the view is asked for once more when a smaller box
    /// may do, or when it was left to this fetch: a helm who no longer moves
    /// the chart reports no new one.</summary>
    private async Task FetchAsync(Coverage area, CancellationToken ct)
    {
        bool again = false;
        try
        {
            await Task.Delay(FetchDebounce, _time, ct);
            var box = area.Box;
            var fresh = await _service.FetchAsync(box.South, box.West, box.North, box.East, area.Categories, ct);
            if (ct.IsCancellationRequested) return;
            if (fresh is null)
            {
                again = _leftToPending;
                return;
            }
            bool allHeld = await _cache.MergeAsync(fresh, box, area.Categories, ct) && fresh.Complete;
            // Also when it isn't all: what an earlier fetch brought may have
            // made room for this.
            _fetched = allHeld ? area : null;
            if (ct.IsCancellationRequested) return;
            if (!allHeld)
            {
                again = _leftToPending || area.HasMargin;
                if (area.HasMargin)
                {
                    // Smaller than any still remembered, or it had no margin.
                    _tooTall = box.North - box.South;
                    _tooTallAt = _time.GetTimestamp();
                }
            }
            await RenderFromCacheAsync();
        }
        catch (OperationCanceledException)
        {
            // Helm panned elsewhere / page unmounting / settings flipped:
            // the next ScheduleFetch replaces this one's work.
        }
        catch (Exception ex)
        {
            // Per IMarinePoiService contract the service swallows
            // its own transient errors; a leak here would be a
            // logic bug in the controller. Log so it's visible
            // and don't propagate to the page.
            _logger.LogWarning(ex, "[marine-poi] fetch task failed");
        }
        finally
        {
            if (ReferenceEquals(_pending, area))
            {
                _pending = null;
                if (again) ScheduleFetch();
            }
        }
    }

    private bool IsTooTall(GeoBounds box) =>
        box.North - box.South >= _tooTall && _time.GetElapsedTime(_tooTallAt) < TooTallKept;

    /// <summary>The view with <see cref="FetchMargin"/> on each side, no
    /// further than a pole or the antimeridian. A view across the
    /// antimeridian gets no margin to its sides.</summary>
    private static GeoBounds WithMargin(GeoBounds view)
    {
        double lat = (view.North - view.South) * FetchMargin;
        double lon = Math.Max(0, view.East - view.West) * FetchMargin;
        return new(
            Math.Max(-90, view.South - lat), Math.Min(view.West, Math.Max(-180, view.West - lon)),
            Math.Min(90, view.North + lat), Math.Max(view.East, Math.Min(180, view.East + lon)));
    }

    /// <summary>What one fetch asks for: a view, or more than that.</summary>
    private sealed record Coverage(GeoBounds Box, ImmutableHashSet<MarinePoiCategory> Categories, bool HasMargin)
    {
        public bool Covers(GeoBounds view, ImmutableHashSet<MarinePoiCategory> categories) =>
            Box.South <= view.South && view.North <= Box.North
            && Box.West <= view.West && view.East <= Box.East
            // One of them across the antimeridian: not comparable.
            && Box.West <= Box.East == view.West <= view.East
            && categories.IsSubsetOf(Categories);
    }

    // Asked for on every viewport and fetch, and built anew only when a
    // category switch changed.
    private ImmutableHashSet<MarinePoiCategory> GetEnabledCategories()
    {
        var flags = SnapshotFlags();
        if (_enabled is null || flags != _enabledFlags)
        {
            var b = ImmutableHashSet.CreateBuilder<MarinePoiCategory>();
            if (flags.Fuel) b.Add(MarinePoiCategory.Fuel);
            if (flags.Marina) b.Add(MarinePoiCategory.Marina);
            if (flags.Harbour) b.Add(MarinePoiCategory.Harbour);
            if (flags.Mooring) b.Add(MarinePoiCategory.Mooring);
            if (flags.Slipway) b.Add(MarinePoiCategory.Slipway);
            if (flags.Pier) b.Add(MarinePoiCategory.Pier);
            if (flags.Chandlery) b.Add(MarinePoiCategory.Chandlery);
            if (flags.DrinkingWater) b.Add(MarinePoiCategory.DrinkingWater);
            if (flags.PumpOut) b.Add(MarinePoiCategory.PumpOut);
            _enabled = b.ToImmutable();
            _enabledFlags = flags;
        }
        return _enabled;
    }

    /// <param name="pois">Each has at least one of the
    /// <paramref name="enabled"/> categories.</param>
    /// <param name="enabled">What the helm ticked.</param>
    private static MarinePoiPayload[] ToPayloads(
        IReadOnlyList<MarinePoi> pois, ImmutableHashSet<MarinePoiCategory> enabled)
    {
        var arr = new MarinePoiPayload[pois.Count];
        for (int i = 0; i < pois.Count; i++)
        {
            var p = pois[i];
            arr[i] = new MarinePoiPayload(p.Id, p.Categories.First(enabled.Contains), p.Lat, p.Lon, p.Name, p.Tags);
        }
        return arr;
    }
}
