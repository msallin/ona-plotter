namespace OnaPlotter.Engine.Charts;

/// <summary>
/// Port of <c>chartDownshift.js</c>: when a chart's metadata claims a
/// higher native zoom than its tiles reach, repeated 404s at the current
/// cap lower the cap by one, never below <c>minZoom + 1</c>. Internal to
/// <see cref="Tiles.ChartTiles"/>, which feeds it every failure and load
/// of its chart and applies a new cap with
/// <see cref="Tiles.ChartTileSource.WithMaxNativeZoom"/> (keeping the
/// chart's visible band, <see cref="Tiles.ChartTileSource.MaxZoom"/>), so
/// the cap has one owner and the host calls nothing.
///
/// <para>Only HTTP 404s on visible tiles at the cap count. A network
/// failure (status 0) on a boat's flaky wifi says nothing about the
/// pyramid and must not ratchet the chart down for the rest of the
/// session; nor does a ring prefetch, which can fall outside a chart's
/// real coverage. A tile at the cap that loads proves the cap and resets
/// the count, so only consecutive failures shift.</para>
/// </summary>
internal sealed class ChartNativeZoomCalibrator
{
    /// <summary>404s at the current cap before the metadata is
    /// believed wrong; one trips on a transient 404, three keeps tiles
    /// blank too long. Same value as <c>CHART_DOWNSHIFT_THRESHOLD</c>.</summary>
    public const int Threshold = 2;

    private readonly int _minZoom;
    private int _errorsAtCap;

    public ChartNativeZoomCalibrator(int minZoom, int declaredMaxNativeZoom)
    {
        _minZoom = minZoom;
        MaxNativeZoom = declaredMaxNativeZoom;
    }

    /// <summary>Current native cap, lowered by each downshift.</summary>
    public int MaxNativeZoom { get; private set; }

    /// <summary>Records a failed tile. Returns true when the cap dropped
    /// (the caller re-selects tiles with the new cap).</summary>
    /// <param name="tileZ">Zoom of the failed tile.</param>
    /// <param name="httpStatus">HTTP status, 0 for a network failure.</param>
    /// <param name="wasVisible">Whether the tile was in the visible set
    /// (<see cref="Tiles.TileSelection.IsVisible"/>)
    /// (not a ring prefetch) when it failed.</param>
    public bool OnTileFailed(int tileZ, int httpStatus, bool wasVisible)
    {
        if (httpStatus != 404 || !wasVisible) return false;
        if (tileZ != MaxNativeZoom) return false;
        _errorsAtCap++;
        if (_errorsAtCap < Threshold) return false;
        // Floor: keep at least one level above minZoom to render at.
        if (MaxNativeZoom <= _minZoom + 1) return false;
        MaxNativeZoom--;
        _errorsAtCap = 0;
        return true;
    }

    /// <summary>Records a loaded tile; one at the cap resets the 404 count.</summary>
    public void OnTileLoaded(int tileZ)
    {
        if (tileZ == MaxNativeZoom) _errorsAtCap = 0;
    }
}
