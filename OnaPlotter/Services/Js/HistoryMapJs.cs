using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Engine;
using OnaPlotter.Services.Bench;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Js;

/// <summary>One base tile layer of the History map. <paramref name="Overlay"/>
/// marks a seamark-style overlay (<see cref="Models.SignalkChart.IsOverlay"/>):
/// transparent where it has nothing, answering 404 for such tiles.</summary>
public sealed record HistoryBaseLayer(
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("maxZoom")] int MaxZoom,
    [property: JsonPropertyName("opacity")] double Opacity,
    [property: JsonPropertyName("attribution")] string Attribution,
    [property: JsonPropertyName("overlay")] bool Overlay = false);

/// <summary>
/// <see cref="IHistoryMapJs"/> over <c>wwwroot/js/historyMapLayer.js</c>,
/// the History page's own Leaflet instance, created by
/// <see cref="MapEngineFactory.CreateHistoryMapAsync"/>. It owns the
/// module: <see cref="DisposeAsync"/> removes the map, gates every call
/// and releases the module. Centralises the JSDisconnected /
/// ObjectDisposed swallow for page teardown races, so after disposal
/// every call is a silent no-op.
/// </summary>
public sealed class HistoryMapJs : IHistoryMapJs
{
    /// <summary>The module's path, for <see cref="ModuleImports.ImportModuleAsync"/>.</summary>
    public const string ModulePath = "./js/historyMapLayer.js";

    private readonly IJSObjectReference _module;
    private readonly SafeJsModule _js;
    private readonly ILogger _logger;
    private readonly MapEngineHealth _health = new();
    private DotNetObjectReference<CallbackRelay>? _callbacks;
    private bool _disposed;

    /// <summary>The <c>[JSInvokable]</c> end of the JS callbacks
    /// (<c>historyMapLayer.js</c> invokes these names), forwarding to the
    /// page's <see cref="IHistoryMapCallbacks"/>.</summary>
    internal sealed class CallbackRelay(IHistoryMapCallbacks page)
    {
        [JSInvokable]
        public void OnHistoryViewportChanged(double south, double west, double north, double east)
            => page.OnHistoryViewportChanged(south, west, north, east);

        [JSInvokable]
        public Task OpenTripDetailFromMap(int idx) => page.OpenTripDetailFromMap(idx);
    }

    /// <param name="module">The imported <see cref="ModulePath"/>; this
    /// wrapper disposes it.</param>
    /// <param name="logger">The History page's logger, for a failed
    /// teardown.</param>
    public HistoryMapJs(IJSObjectReference module, ILogger logger)
    {
        _module = module ?? throw new ArgumentNullException(nameof(module));
        _js = new SafeJsModule(module);
        _logger = logger;
        Bench = new LeafletBenchJs(_js);
    }

    public MapEngineKind Kind => MapEngineKind.Leaflet;
    public IMapEngineHealth Health => _health;
    public IMapTestApi TestApi => NoGpuContextTestApi.Instance;
    public IBenchApi Bench { get; }

    /// <summary>OSM basemap plus the OpenSeaMap seamark overlay, taken
    /// from <see cref="BuiltInCharts"/> so the tile URLs and attributions
    /// exist once in the codebase.</summary>
    public static IReadOnlyList<HistoryBaseLayer> DefaultBaseLayers { get; } =
        BuiltInCharts.All
            .Select(c => new HistoryBaseLayer(c.Url ?? "", c.MaxZoom ?? 19, c.Opacity, c.Attribution, c.IsOverlay))
            .ToArray();

    /// <summary>Convert a SignalK chart's <c>[west, south, east, north]</c>
    /// bounds into Leaflet's <c>[[south, west], [north, east]]</c>.
    /// Null for missing, wrong-length or non-finite bounds (seen on
    /// hand-rolled tile sets), which leaves the layer unclipped.</summary>
    public static double[][]? ToLeafletBounds(double[]? westSouthEastNorth)
    {
        if (westSouthEastNorth is not { Length: 4 } b || !AllFinite(b)) return null;
        return [[b[1], b[0]], [b[3], b[2]]];
    }

    private static bool AllFinite(double[] values)
    {
        foreach (double v in values)
        {
            if (!double.IsFinite(v)) return false;
        }
        return true;
    }

    /// <summary>Leaflet draws as soon as the map exists, so a returned
    /// <c>initHistoryMap</c> is the first frame (as on the chart page). A
    /// map disposed before the call landed never drew.</summary>
    public async Task InitAsync(string elementId, double lat, double lon, int zoom,
        IReadOnlyList<HistoryBaseLayer> baseLayers, IHistoryMapCallbacks callbacks)
    {
        ArgumentNullException.ThrowIfNull(callbacks);
        _callbacks?.Dispose();
        _callbacks = DotNetObjectReference.Create(new CallbackRelay(callbacks));
        await _js.InvokeVoidAsync("initHistoryMap", elementId, lat, lon, zoom, baseLayers, _callbacks);
        if (!_disposed) _health.RaiseFirstFrame();
    }

    /// <summary>Nothing to do: the page's night class already dims Leaflet's
    /// tiles (<c>.leaflet-tile-pane::after</c> in app.css).</summary>
    public Task SetNightModeAsync(bool enabled) => Task.CompletedTask;

    public Task SetViewAsync(double lat, double lon, int zoom)
        => _js.InvokeVoidAsync("setView", lat, lon, zoom);

    public Task SetBoatMarkerAsync(double lat, double lon, string color)
        => _js.InvokeVoidAsync("setBoatMarker", lat, lon, color);

    public Task AddChartLayerAsync(string id, string url, int minZoom, int maxZoom,
        double opacity, double[][]? leafletBounds)
        => _js.InvokeVoidAsync("addChartLayer", id, url, minZoom, maxZoom, opacity, leafletBounds);

    public Task RemoveChartLayerAsync(string id) => _js.InvokeVoidAsync("removeChartLayer", id);

    public Task RenderSegmentsAsync(IReadOnlyList<HistorySegmentRender.SegmentPayload> segments, bool fitBounds)
        => _js.InvokeVoidAsync("renderSegments", segments, fitBounds);

    public Task FitSegmentAsync(int segmentIndex) => _js.InvokeVoidAsync("fitSegment", segmentIndex);

    public Task SetPlaybackMarkerAsync(double lat, double lon, string color)
        => _js.InvokeVoidAsync("setPlaybackMarker", lat, lon, color);

    public Task MovePlaybackMarkerAsync(double lat, double lon)
        => _js.InvokeVoidAsync("movePlaybackMarker", lat, lon);

    /// <summary>Current viewport as <c>[south, west, north, east]</c>, or
    /// null when the map is not ready, the page is tearing down, or the
    /// JS side returned a malformed / non-finite tuple.</summary>
    public async Task<double[]?> GetViewportBoundsAsync()
    {
        try
        {
            var raw = await _js.InvokeAsync<double[]?>(null, "getViewportBounds");
            return raw is { Length: 4 } && AllFinite(raw) ? raw : null;
        }
        catch (JSException) { return null; }
    }

    /// <summary>Remove the map, gate every later call and release the
    /// module. A Leaflet teardown error is logged, never thrown: the helm
    /// is already navigating away. Idempotent.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await _js.InvokeVoidAsync("disposeHistoryMap"); }
        catch (JSException ex) { _logger.LogHandledError("[history] dispose failed", ex); }
        catch (TaskCanceledException) { }
        _js.MarkDisposed();
        _callbacks?.Dispose();
        await _module.DisposeQuietlyAsync();
    }
}
