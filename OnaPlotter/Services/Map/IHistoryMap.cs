using OnaPlotter.Engine;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// What the History map reports to its page. Calls come after the event that
/// caused them, never from inside a map call the page made.
/// </summary>
public interface IHistoryMapCallbacks
{
    /// <summary>The viewport settled after a pan, zoom or programmatic
    /// move, as south, west, north, east degrees.</summary>
    void OnHistoryViewportChanged(double south, double west, double north, double east);

    /// <summary>The helm tapped or clicked a segment; the index is into
    /// the full segments array (<c>SegmentPayload.Index</c>).</summary>
    Task OpenTripDetailFromMap(int segmentIndex);
}

/// <summary>
/// Typed C# contract over the History page's map: base layers, chart
/// layers, the trip segments, the boat and playback markers and the
/// viewport read-back, plus the engine's health.
/// The page that created it disposes it: that removes the map and
/// releases its renderer, and every call after is a silent no-op.
/// </summary>
public interface IHistoryMap : IDisposable
{
    /// <summary>Raises <see cref="IMapEngineHealth.FirstFrame"/> once the
    /// map has drawn after <see cref="Init"/>.</summary>
    IMapEngineHealth Health { get; }

    /// <summary>Mount the map in <paramref name="elementId"/>.
    /// <paramref name="callbacks"/> receives viewport-change and
    /// segment-click callbacks until the map is disposed.</summary>
    void Init(string elementId, double lat, double lon, int zoom,
        IReadOnlyList<HistoryBaseLayer> baseLayers, IHistoryMapCallbacks callbacks);

    /// <summary>Night mode on the base layers and charts, as on the chart
    /// page; the track and the markers keep their colours.</summary>
    void SetNightMode(bool enabled);

    /// <summary>The helm's theme for the chart, as on the chart page.</summary>
    void SetChartTheme(ChartThemeChoice choice);

    /// <summary>The page's theme classes changed: the map's colours are read
    /// again.</summary>
    void RefreshPalette();

    /// <summary>Bigger names on the vector base map, as on the chart
    /// page.</summary>
    void SetBigType(bool enabled);

    /// <summary>Draws the vector base layer from <paramref name="url"/>, or
    /// from there on; the old address's tiles stay until the new ones cover
    /// them. Nothing without such a layer.</summary>
    void SetVectorTileUrl(string url);

    void SetView(double lat, double lon, int zoom);

    /// <summary>The boat at a fix; one that is not
    /// <paramref name="current"/> is told as the last one.</summary>
    void SetBoatMarker(double lat, double lon, string color, bool current);

    /// <summary><paramref name="bounds"/> is <c>[west, south, east, north]</c>
    /// as the charts API gives them, null for unclipped; a zoom is 0 when
    /// not told.</summary>
    void AddChartLayer(string id, string url, int minZoom, int maxZoom,
        double opacity, double[]? bounds);

    void RemoveChartLayer(string id);

    void RenderSegments(IReadOnlyList<OnaPlotter.Utilities.HistorySegmentRender.SegmentPayload> segments, bool fitBounds);

    void FitSegment(int segmentIndex);

    void SetPlaybackMarker(double lat, double lon, string color);

    void MovePlaybackMarker(double lat, double lon);

    /// <summary>Takes the playback marker off until it is set again.</summary>
    void HidePlaybackMarker();

    /// <summary>Current viewport as <c>[south, west, north, east]</c>, or
    /// null when the map is not ready or the page is tearing down.</summary>
    double[]? GetViewportBounds();
}
