using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Makes records of the tiles of one style, those
/// <see cref="VectorTileStore"/> says are next, one tile at a time and in
/// small steps: it reads the file, has
/// <see cref="TileGeometryBuilder"/> build it, then has its names
/// (<see cref="NameReader"/>) or, of an electronic chart
/// (<see cref="VectorChartStyle.HasMarks"/>), its marks
/// (<see cref="S57MarkReader"/>) read. A tile that went back to the
/// queue meanwhile, or came anew, is started over. Not thread safe.
/// </summary>
public sealed class VectorTileDecoder
{
    // Of TileGeometryBuilder.Continue: small, so whoever keeps to a time can
    // look at the clock in between.
    private const int WorkPerStep = 2_000;

    private readonly VectorTileStore _store;
    private readonly MvtTileIndex _index = new();
    // One of the two, by the style.
    private readonly NameReader? _names;
    private readonly S57MarkReader? _marks;
    // The records are made and the names or marks are being read.
    private bool _built;

    public VectorTileDecoder(VectorTileStore store, VectorChartStyle style)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(style);
        _store = store;
        if (style.HasMarks) _marks = new S57MarkReader(style.DisplayTilePx);
        else _names = new NameReader();
        Tile = new TileGeometryBuilder(style.Rules, new BuilderOptions(DisplayTilePx: style.DisplayTilePx, KeepsEveryPoint: style.Missing == MissingTile.Coarser));
        Palette = style.Light;
    }

    /// <summary>The records of the tile <see cref="Step"/> finished, until its
    /// next call.</summary>
    public TileGeometryBuilder Tile { get; }

    /// <summary>The names of that tile, as long.</summary>
    public ReadOnlySpan<TileName> Names => _names is null ? [] : _names.Names;

    /// <summary>The marks of that tile, as long.</summary>
    public ReadOnlySpan<S57Mark> Marks => _marks is null ? [] : _marks.Marks;

    /// <summary>The soundings of that tile, as long.</summary>
    internal ReadOnlySpan<S57Sounding> Soundings => _marks is null ? [] : _marks.Soundings;

    /// <summary>The facts of those marks, as long.</summary>
    internal ReadOnlySpan<byte> Facts => _marks is null ? [] : _marks.Facts;

    /// <summary>Some of that tile's marks could not be read.</summary>
    public bool LacksMarks => _marks?.LacksMarks == true;

    /// <summary>The colours that tile has.</summary>
    public StylePalette Palette { get; private set; }

    /// <summary>Why the tile <see cref="Step"/> finished cannot be
    /// drawn.</summary>
    public DecodeFailure Failure { get; private set; }

    /// <summary>Goes on with a tile; true once it is finished or has
    /// failed. The caller then tells the store.</summary>
    /// <param name="entry">The store's
    /// <see cref="VectorTileStore.PickNext"/>.</param>
    /// <param name="palette">For a tile that starts; one under way keeps its
    /// own.</param>
    /// <param name="cameraBusy">A gesture or an animated move runs: the tile
    /// is parked at a large polygon.</param>
    public bool Step(VectorTileEntry entry, StylePalette palette, bool cameraBusy)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var file = entry.Bytes.AsSpan(0, entry.ByteLength);
        bool starts = entry.State == VectorTileState.Queued;
        _store.MarkDecoding(entry.Key);
        if (starts)
        {
            Palette = palette;
            _built = false;
            Failure = MvtReader.Index(file, _index);
            if (Failure != DecodeFailure.None) return true;
            Tile.Start(_index, entry.Key.Tile.Z, palette);
        }
        if (_built) return _names?.Continue(file, _index, WorkPerStep) ?? _marks!.Continue(file, _index, WorkPerStep);
        if (Tile.Continue(file, _index, WorkPerStep, allowLargePolygons: !cameraBusy))
        {
            Failure = Tile.Failure;
            if (Failure != DecodeFailure.None) return true;
            _built = true;
            _names?.Start(entry.Key.Tile);
            _marks?.Start();
        }
        else if (Tile.IsParked) _store.MarkParked(entry.Key);
        return false;
    }
}
