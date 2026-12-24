using OnaPlotter.Engine;
using OnaPlotter.Services.Bench;

namespace OnaPlotter.Services.Js;

/// <summary>
/// What the History map reports to its page. Engine-neutral: the Leaflet
/// map relays its JS callbacks here (<see cref="HistoryMapJs"/>), the GL
/// map calls it from C#. Calls come after the event that caused them,
/// never from inside a map call the page made.
/// </summary>
public interface IHistoryMapCallbacks
{
    /// <summary>The viewport settled after a pan, zoom or programmatic
    /// move (Leaflet's <c>moveend</c>), as south, west, north, east degrees.</summary>
    void OnHistoryViewportChanged(double south, double west, double north, double east);

    /// <summary>The helm tapped or clicked a segment; the index is into
    /// the full segments array (<c>SegmentPayload.Index</c>).</summary>
    Task OpenTripDetailFromMap(int segmentIndex);
}

/// <summary>
/// Typed C# contract over the History page's map: base layers, chart
/// layers, the trip segments, the boat and playback markers and the
/// viewport read-back, plus the engine surfaces the bake-off bench drives
/// (the same four <see cref="IMapEngineSession"/> carries for the chart
/// page). The page that created it disposes it: that removes the map and
/// releases its module, and every call after is a silent no-op.
/// </summary>
public interface IHistoryMapJs : IAsyncDisposable
{
    /// <summary>The engine drawing this map.</summary>
    MapEngineKind Kind { get; }

    /// <summary>Raises <see cref="IMapEngineHealth.FirstFrame"/> once the
    /// map has drawn after <see cref="InitAsync"/>.</summary>
    IMapEngineHealth Health { get; }

    /// <summary>Forced context loss for the bench; engines without a GPU
    /// context return <see cref="NoGpuContextTestApi.Instance"/>.</summary>
    IMapTestApi TestApi { get; }

    /// <summary>The bake-off scene on this map (<c>/history?bench=</c>).
    /// Every engine implements it here; on a north-up engine
    /// <see cref="IBenchApi.SetBearingAsync"/> is a no-op.</summary>
    IBenchApi Bench { get; }

    /// <summary>Mount the map in <paramref name="elementId"/>.
    /// <paramref name="callbacks"/> receives viewport-change and
    /// segment-click callbacks until the map is disposed.</summary>
    Task InitAsync(string elementId, double lat, double lon, int zoom,
        IReadOnlyList<HistoryBaseLayer> baseLayers, IHistoryMapCallbacks callbacks);

    /// <summary>Night mode on the base layers and charts, as on the chart
    /// page; the track and the markers keep their colours.</summary>
    Task SetNightModeAsync(bool enabled);

    Task SetViewAsync(double lat, double lon, int zoom);

    Task SetBoatMarkerAsync(double lat, double lon, string color);

    /// <summary><paramref name="leafletBounds"/> is
    /// <c>[[south, west], [north, east]]</c>
    /// (<see cref="HistoryMapJs.ToLeafletBounds"/>), null for unclipped.</summary>
    Task AddChartLayerAsync(string id, string url, int minZoom, int maxZoom,
        double opacity, double[][]? leafletBounds);

    Task RemoveChartLayerAsync(string id);

    Task RenderSegmentsAsync(IReadOnlyList<OnaPlotter.Utilities.HistorySegmentRender.SegmentPayload> segments, bool fitBounds);

    Task FitSegmentAsync(int segmentIndex);

    Task SetPlaybackMarkerAsync(double lat, double lon, string color);

    Task MovePlaybackMarkerAsync(double lat, double lon);

    /// <summary>Current viewport as <c>[south, west, north, east]</c>, or
    /// null when the map is not ready, the page is tearing down, or the
    /// read-back was malformed.</summary>
    Task<double[]?> GetViewportBoundsAsync();
}
