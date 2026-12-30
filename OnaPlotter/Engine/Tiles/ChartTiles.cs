using OnaPlotter.Engine.Charts;

namespace OnaPlotter.Engine.Tiles;

/// <summary>
/// When a replacement source (<see cref="MapFrame.ReplaceSource"/>) may take
/// over from the drawn one.
/// </summary>
public enum SwapPolicy
{
    /// <summary>Charts: the new source must cover what is drawn. A 404 is a
    /// hole, and a coarser tile in it (<see cref="MissingTile.Coarser"/>)
    /// stands only against a hole of the drawn one, never against a finer tile
    /// that has loaded. A source with nothing to show never takes over. So a broken
    /// or shrunk edition cannot replace a good one.</summary>
    Coverage,

    /// <summary>The rain radar and other time series: the newest frame wins once
    /// it is in. A 404 means "no data here" and counts as covered, so a
    /// frame with holes, or with no data in view, is a valid picture. A
    /// 404 says nothing about the pyramid either: such a source never
    /// downshifts (it keeps its declared metadata, and so do its
    /// replacements), and its 404'd visible tiles are asked again every
    /// <see cref="TileRetryPolicy.RetryMaxMs"/>, so a glitch frame fills in.</summary>
    Freshness,
}


/// <summary>
/// One chart layer's tiles in the frame loop: its source handle, metadata
/// and rings, its <see cref="TileSelection"/>, and the inputs that
/// selection was computed for.
///
/// <para><b>Caching rule.</b> A selection is a function of the camera
/// (<see cref="MapCamera.Version"/>), the chart (<see cref="Chart"/>,
/// replaced on a downshift), the ring count and the residency of the
/// chart's tiles it depends on (<see cref="TileGeneration"/>, bumped by a
/// load, failure or loss of such a tile). <see cref="Update"/> re-selects
/// only when one of them differs from <see cref="ComputedForVersion"/> and
/// <see cref="ComputedForTileGeneration"/> (and the chart and rings it
/// recorded); otherwise it costs four comparisons. So a frame in which the
/// camera did not move and no tile of the chart changed does no tile
/// work at all.</para>
///
/// <para><b>Content, not version.</b> When only the camera moved, the
/// new covering is compared with the current one, tile for tile; the tile
/// sets change only when the view crosses a tile edge, so a pan inside
/// the tiles it already covers keeps the selection and its draw list and
/// reports no change (no re-request, no batch rebuild, no retain).</para>
/// </summary>
public sealed class ChartTiles
{
    private ChartTileSource _chart;
    private readonly ChartNativeZoomCalibrator _calibrator;
    private int _rings;
    private ChartTileSource? _computedForChart;
    private int _computedForRings;

    /// <param name="source">The host's handle for the chart
    /// (<see cref="TileKey.Source"/>).</param>
    /// <param name="chart">The chart's tile metadata.</param>
    /// <param name="rings">Off-screen rings (<see cref="TileBudget.RingsFor"/>).</param>
    /// <param name="urlTemplate">The source's tile URL template.</param>
    internal ChartTiles(int source, ChartTileSource chart, int rings, string urlTemplate = "",
        SwapPolicy policy = SwapPolicy.Coverage, TileSourceKind kind = TileSourceKind.Texture)
    {
        Policy = policy;
        Kind = kind;
        ArgumentNullException.ThrowIfNull(chart);
        ArgumentOutOfRangeException.ThrowIfNegative(rings);
        Source = source;
        _chart = chart;
        _calibrator = new ChartNativeZoomCalibrator(chart.MinZoom, chart.MaxNativeZoom);
        _rings = rings;
        UrlTemplate = urlTemplate;
    }

    public int Source { get; }

    /// <summary>The tile URL template JS fetches this source with; fixed
    /// for the handle's life. A new URL is a new source
    /// (<see cref="MapFrame.ReplaceSource"/>).</summary>
    public string UrlTemplate { get; }

    /// <summary>True while this source loads behind the one it replaces
    /// (<see cref="MapFrame.ReplaceSource"/>): it selects, requests and
    /// retains, but is not drawn until it may take over.</summary>
    public bool IsStaged => Replaces is not null;

    /// <summary>True while this source waits for the staged one ahead of
    /// it to take over: nothing is requested for it yet, and a newer
    /// replacement takes its place (<see cref="MapFrame.ReplaceSource"/>).</summary>
    public bool IsQueued { get; internal set; }

    /// <summary>When a replacement of this source may take over.</summary>
    public SwapPolicy Policy { get; }

    /// <summary>What its tiles are; a replacement's are the same.</summary>
    public TileSourceKind Kind { get; }

    // While staged, the drawn chart this one replaces; and on that chart,
    // its staged replacement.
    internal ChartTiles? Replaces;
    internal ChartTiles? ReplacedBy;
    // On a drawn chart: the newest replacement waiting behind ReplacedBy.
    internal ChartTiles? Queued;

    // The selection changed and its pending tiles are yet to be requested.
    internal bool RequestsStale;

    // The visible tiles were requested since, the ring tiles not all yet:
    // the frame holds them back (MapFrame, "Order of requests").
    internal bool RingsOwed;

    // The frame's id for the origin of UrlTemplate (see UrlOrigin), set
    // once when the frame adds the source.
    internal int Origin;

    /// <summary>The chart's metadata, with the native cap the downshift
    /// has settled on (repeated visible 404s at the cap lower it, see
    /// <see cref="ChartNativeZoomCalibrator"/>); a change re-selects on the
    /// next <see cref="Update"/>. Set by the frame, and with another
    /// <see cref="ChartTileSource.RingTileBytes"/> by what draws the
    /// chart.</summary>
    public ChartTileSource Chart
    {
        get => _chart;
        internal set => _chart = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>Off-screen rings; a change re-selects on the next
    /// <see cref="Update"/>. A staged source loads its visible tiles only
    /// (no rings, so a swap retains at most one extra viewport): rings set
    /// on it are kept and applied when it takes over.</summary>
    public int Rings
    {
        get => IsStaged ? _ringsAfterSwap : _rings;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            if (IsStaged) _ringsAfterSwap = value;
            else _rings = value;
        }
    }

    // A staged source's rings once it takes over.
    private int _ringsAfterSwap;

    // Staging: no rings until the swap, which restores them.
    internal void Stage(ChartTiles replaces, double deadlineMs)
    {
        _ringsAfterSwap = _rings;
        _rings = 0;
        Replaces = replaces;
        SwapDeadlineMs = deadlineMs;
        Stalled = false;
        DeadlineChecked = false;
        IsQueued = false;
    }

    internal void Unstage()
    {
        Replaces = null;
        _rings = _ringsAfterSwap;
    }

    // While staged: from when the swap may go through with partial
    // coverage, whether that moment has been checked, and whether a reply
    // or a re-selection asks for a readiness check.
    internal double SwapDeadlineMs;
    internal bool DeadlineChecked;
    internal bool SwapCheck;
    // While staged: past the deadline, unable to take over, and with
    // nothing left that could change that (see MapFrame.IsSwapStalled).
    // Recomputed with every swap check, so reading it costs nothing.
    internal bool Stalled;

    public TileSelection Selection { get; } = new();

    /// <summary>Bumped whenever a tile the selection depends on changes
    /// residency (loaded, failed, lost); part of the selection's inputs.</summary>
    public long TileGeneration { get; private set; }

    /// <summary>Camera <see cref="MapCamera.Version"/> the selection was
    /// computed for; -1 before the first selection and after
    /// <see cref="Invalidate"/>.</summary>
    public long ComputedForVersion { get; private set; } = -1;

    /// <summary><see cref="TileGeneration"/> the selection was computed
    /// for; -1 before the first selection.</summary>
    public long ComputedForTileGeneration { get; private set; } = -1;

    /// <summary>Records that one of this chart's tiles changed residency.
    /// A tile the current selection does not depend on
    /// (<see cref="TileSelection.DependsOn"/>: a ring prefetch, a tile off
    /// screen at the request zoom) bumps nothing, so prefetches loading
    /// during a pan cost no re-selection.</summary>
    internal void MarkTileChanged(TileId tile)
    {
        if (Selection.DependsOn(tile)) TileGeneration++;
    }

    // A tile of this chart loaded: one at the cap proves the cap.
    internal void OnTileLoaded(TileId tile) => _calibrator.OnTileLoaded(tile.Z);

    // A request failed; under Coverage a visible 404 at the cap counts
    // towards a downshift, which this applies at once (the next Update
    // re-selects). Under Freshness a 404 is "no data", never a cap, and the
    // zooms of a source of data are known, not guessed.
    internal void OnTileFailed(TileId tile, int httpStatus, bool wasVisible)
    {
        if (Policy == SwapPolicy.Freshness || Kind == TileSourceKind.Bytes) return;
        if (_calibrator.OnTileFailed(tile.Z, httpStatus, wasVisible))
            _chart = _chart.WithMaxNativeZoom(_calibrator.MaxNativeZoom);
    }

    /// <summary>Forces the next <see cref="Update"/> to re-select (context
    /// restore: everything is to be requested again).</summary>
    internal void Invalidate()
    {
        ComputedForVersion = -1;
        ComputedForTileGeneration = -1;
    }

    /// <summary>
    /// Re-selects into <see cref="Selection"/> when the camera, the chart,
    /// the rings or this chart's tiles changed since the last selection;
    /// returns whether the selection changed (the caller then retains,
    /// requests and rebuilds the chart's draw batch): a camera move that
    /// leaves the tile sets as they were does not. <paramref name="stateOf"/> is
    /// read only when it re-selects; pass a delegate created once.
    /// </summary>
    internal bool Update(MapCamera camera, Func<TileId, TileState> stateOf)
    {
        ArgumentNullException.ThrowIfNull(camera);
        ArgumentNullException.ThrowIfNull(stateOf);
        bool sameInputs = TileGeneration == ComputedForTileGeneration
            && ReferenceEquals(_chart, _computedForChart) && _rings == _computedForRings;
        if (sameInputs && camera.Version == ComputedForVersion) return false;
        bool changed = TilePyramid.Reselect(camera, _chart, _rings, stateOf, Selection, keepIfSameTiles: sameInputs);
        ComputedForVersion = camera.Version;
        ComputedForTileGeneration = TileGeneration;
        _computedForChart = _chart;
        _computedForRings = _rings;
        return changed;
    }
}
