using System.Runtime.InteropServices;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Vector;

/// <summary>How <see cref="TileGeometryBuilder"/> works.</summary>
/// <param name="ThinPx">Points nearer than this on screen are dropped
/// (<see cref="PointThinning"/>).</param>
/// <param name="DisplayTilePx">The CSS px a tile is drawn over at its own
/// zoom.</param>
/// <param name="LargePolygonPoints">A polygon of more points waits until
/// large ones are allowed, so a gesture stays smooth.</param>
public sealed record BuilderOptions(
    double ThinPx = 0.5,
    int DisplayTilePx = 512,
    int LargePolygonPoints = 5_000);

/// <summary>
/// Turns one indexed tile into what the renderer draws: batches of
/// <see cref="IndexedTriangles"/> and two streams of <see cref="LineRecord"/>s,
/// in world units from the tile's north-west corner. Every feature with a rule
/// is decoded, cut at the tile's edge, thinned and written; polygons go
/// through <see cref="PolygonFill"/>.
///
/// <para><b>Order.</b> The first fragment drawn on a pixel stays, so what
/// lies on top must come first, whichever order the tile has it in: records
/// are gathered per rule and joined at the end by the style's write
/// orders.</para>
///
/// <para><b>In parts.</b> <see cref="Continue"/> stops between steps (a
/// feature, a polygon, a part of a fill) once its work is used up and goes
/// on there the next time. What is built does not depend on where it
/// stopped.</para>
///
/// <para><b>Memory.</b> One builder makes one tile at a time and reuses its
/// buffers. Those a tile out of the ordinary made large are given up after
/// it. Not thread safe.</para>
/// </summary>
public sealed class TileGeometryBuilder
{
    // Of a fill's outline.
    private const float OutlinePx = 1;

    // The vertices ear cutting may look at per polygon, about 2 ms on a
    // desktop: it is not broken off. No polygon of the heaviest real tiles
    // takes more. One that does is cut into trapezoids, which can be broken
    // off but take twice the memory.
    private const int EarWork = 500_000;

    /// <summary>Points of a feature's lines written per step.</summary>
    internal const int LinePointsPerStep = 5_000;

    // Kept from tile to tile: room for polygons several times the largest
    // real ones, and twice what the heaviest real tiles in a row need for
    // their records.
    private const int KeptPoints = 100_000;
    private const long KeptRecordBytes = 18 * 1024 * 1024;

    // What the next step does.
    private enum Step : byte { Idle, Layer, Feature, Lines, Polygon, StartFill, Fill, Join, Done }

    private readonly VectorStyle _style;
    private PolygonFill _fill = new(EarWork);
    private readonly BuilderOptions _options;
    private readonly StyleMatcher _matcher;
    private readonly MvtFeatureBuffer _feature = new();

    // The records of each rule, then those of the tile.
    private readonly FillPieces[] _ruleFills;
    private readonly RecordStream<float>[] _ruleLines;
    private readonly TileFills _fills = new();
    private readonly RecordStream<float> _casings = new(), _lines = new();

    // The tile.
    private Step _step;
    private int _dataZoom;
    private double _tileSize;
    private StylePalette _palette;
    private int _layerCount;
    private int _pointsDecoded;
    private long _recordBytes;

    // Where it is: the layer, the feature of it that comes next, the part of
    // the current feature that comes next, and that feature's rule.
    private int _layer;
    private int _extent;
    private TileScale _scale;
    private double _minDistance;
    private int _nextFeature;
    private int _nextPart;
    private int _rule;

    // The polygon or line in work, in tile units: its points, and where each
    // ring after the first starts.
    private WorldPoint[] _points = [];
    private int _pointCount;
    private int[] _ringStarts = [];
    private int _ringCount;

    public TileGeometryBuilder(VectorStyle style, BuilderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(style);
        _style = style;
        _options = options ?? new BuilderOptions();
        _matcher = new StyleMatcher(style);
        _ruleFills = [.. Enumerable.Range(0, style.Rules.Length).Select(_ => new FillPieces())];
        _ruleLines = [.. Enumerable.Range(0, style.Rules.Length).Select(_ => new RecordStream<float>())];
    }

    /// <summary>Whether the last <see cref="Continue"/> stopped before a
    /// large polygon.</summary>
    public bool IsParked { get; private set; }

    /// <summary>Why the tile cannot be drawn; it has no records
    /// then.</summary>
    public DecodeFailure Failure { get; private set; }

    /// <summary>How many batches the fills are, once the tile is complete:
    /// one, or more for a tile of more vertices than one can have.</summary>
    public int FillBatches => _step == Step.Done ? _fills.Count : 0;

    /// <summary>Batch <paramref name="batch"/> of the fills, a whole one of
    /// <see cref="IndexedTriangles"/>. The first lies on top: they are to be
    /// made in this order, in one coverage group.</summary>
    public ReadOnlySpan<float> Fill(int batch)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(batch, FillBatches);
        return _fills[batch];
    }

    /// <summary><see cref="LineRecord"/>s to be drawn under
    /// <see cref="Lines"/>.</summary>
    public ReadOnlySpan<float> Casings => _step == Step.Done ? _casings.Items : [];

    /// <summary><see cref="LineRecord"/>s, outlines of fills
    /// included.</summary>
    public ReadOnlySpan<float> Lines => _step == Step.Done ? _lines.Items : [];

    /// <summary>The size of the fills, casings and lines together.</summary>
    public long RecordBytes => _step == Step.Done ? sizeof(float) * ((long)_fills.Floats + _casings.Count + _lines.Count) : 0;

    /// <summary>The polygons left out because they cross themselves too
    /// often, have more points than <see cref="DecodeLimits"/> allows or are
    /// too small to see.</summary>
    public int DroppedPolygons { get; private set; }

    /// <summary>Starts a tile, dropping one not finished.</summary>
    /// <param name="index">What <see cref="MvtReader.Index"/> found in
    /// it.</param>
    /// <param name="dataZoom">Its zoom, 0 to 30.</param>
    public void Start(MvtTileIndex index, int dataZoom, in StylePalette palette)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentOutOfRangeException.ThrowIfNegative(dataZoom);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(dataZoom, 30);
        Reset();
        _dataZoom = dataZoom;
        _tileSize = 1.0 / (1 << dataZoom);
        _palette = palette;
        _layerCount = index.LayerCount;
        _step = Step.Layer;
    }

    /// <summary>
    /// Goes on with the tile until it is complete or has failed (true), or
    /// <paramref name="workQuantum"/> is used up (false): about one per point
    /// decoded and per edge or vertex the fill looks at. At least one step is
    /// taken, and none is broken off, so it may take more.
    /// </summary>
    /// <param name="tile">The tile's bytes.</param>
    /// <param name="index">The index given to <see cref="Start"/>.</param>
    /// <param name="allowLargePolygons">False stops before a polygon of more
    /// than <see cref="BuilderOptions.LargePolygonPoints"/>
    /// (<see cref="IsParked"/>); one already started goes on.</param>
    public bool Continue(ReadOnlySpan<byte> tile, MvtTileIndex index, int workQuantum, bool allowLargePolygons)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (_step == Step.Idle) throw new InvalidOperationException("no tile started");
        IsParked = false;
        long workLeft = workQuantum;
        while (_step != Step.Done)
        {
            if (_step == Step.StartFill && !allowLargePolygons && _pointCount > _options.LargePolygonPoints)
            {
                IsParked = true;
                return false;
            }
            workLeft -= Advance(tile, index, (int)Math.Max(1, workLeft));
            if (workLeft <= 0) break;
        }
        return _step == Step.Done;
    }

    /// <summary>Forgets the tile; the buffers are kept for the next, unless
    /// they are far larger than tiles need.</summary>
    public void Reset()
    {
        _step = Step.Idle;
        IsParked = false;
        Failure = DecodeFailure.None;
        DroppedPolygons = 0;
        _pointsDecoded = _layer = _nextFeature = _nextPart = 0;
        _recordBytes = 0;
        ClearRecords();
        GiveUpPolygonRoom();
    }

    private void ClearRecords()
    {
        long room = _fills.Capacity + _casings.Capacity + _lines.Capacity;
        foreach (var fills in _ruleFills) room += fills.Capacity;
        foreach (var lines in _ruleLines) room += lines.Capacity;
        if (room <= KeptRecordBytes)
        {
            foreach (var fills in _ruleFills) fills.Clear();
            foreach (var lines in _ruleLines) lines.Clear();
            _fills.Clear();
            _casings.Clear();
            _lines.Clear();
            return;
        }
        foreach (var fills in _ruleFills) fills.Release();
        foreach (var lines in _ruleLines) lines.Release();
        _fills.Release();
        _casings.Release();
        _lines.Release();
    }

    // The fill's buffers are as large as the polygons it had.
    private void GiveUpPolygonRoom()
    {
        if (_points.Length <= KeptPoints) return;
        _points = [];
        _fill = new PolygonFill(EarWork);
    }

    // Takes one step; the work it took. Only a fill can stop within one, at
    // the work left.
    private long Advance(ReadOnlySpan<byte> tile, MvtTileIndex index, int workLeft)
    {
        switch (_step)
        {
            case Step.Layer: return NextLayer(tile, index);
            case Step.Feature: return NextFeature(tile, index);
            case Step.Lines: return NextLines();
            case Step.Polygon: return NextPolygon();
            case Step.StartFill:
                _fill.Start(Points, RingStarts);
                _step = Step.Fill;
                return _pointCount;
            case Step.Fill: return ContinueFill(workLeft);
            case Step.Join: return Join();
            default: throw new InvalidOperationException($"no step to take: {_step}");
        }
    }

    private int NextLayer(ReadOnlySpan<byte> tile, MvtTileIndex index)
    {
        if (_layer == _layerCount)
        {
            _step = Step.Join;
            return 0;
        }
        var layer = index.Layer(_layer);
        if (_matcher.BindLayer(tile, index, _layer, _dataZoom))
        {
            _extent = layer.Extent;
            _scale = new TileScale(layer.Extent, _tileSize);
            _minDistance = PointThinning.DistanceFor(_options.ThinPx, layer.Extent, _options.DisplayTilePx);
            _nextFeature = 0;
            _step = Step.Feature;
        }
        else _layer++;
        return 1 + layer.KeyCount;
    }

    private int NextFeature(ReadOnlySpan<byte> tile, MvtTileIndex index)
    {
        if (_nextFeature == index.Layer(_layer).FeatureCount)
        {
            _layer++;
            _step = Step.Layer;
            return 0;
        }
        var failure = MvtGeometry.Decode(tile, index, _layer, _nextFeature++, _feature);
        _pointsDecoded += _feature.PointCount;
        if (failure == DecodeFailure.None && _pointsDecoded > DecodeLimits.MaxPoints) failure = DecodeFailure.TooManyPoints;
        if (failure != DecodeFailure.None) return Fail(failure);
        _rule = _matcher.Match(_feature);
        if (_rule >= 0)
        {
            bool fills = _style.Rules[_rule].Part == StylePart.Fill;
            _nextPart = 0;
            if (fills && _feature.Type == MvtGeometryType.Polygon) _step = Step.Polygon;
            else if (!fills && _feature.Type == MvtGeometryType.LineString) _step = Step.Lines;
        }
        return 1 + _feature.PointCount;
    }

    private int Fail(DecodeFailure failure)
    {
        Reset();
        Failure = failure;
        _step = Step.Done;
        return 0;
    }

    // Takes the feature's next polygon, an exterior ring and the holes after
    // it, cut and thinned. The first ring is an exterior one, so those that
    // run its way are too, also in a feature with every ring the wrong way
    // round. Without roles to go by, all rings are one polygon: filled by the
    // even-odd rule, they come out right however they lie.
    private int NextPolygon()
    {
        if (_nextPart == _feature.PartCount)
        {
            _step = Step.Feature;
            return 0;
        }
        _pointCount = _ringCount = 0;
        int read = 0;
        bool thinnedAway = false, ofRoles = _feature.WindingReliable, outside = false;
        int most = ofRoles ? DecodeLimits.MaxPolygonPoints : DecodeLimits.MaxUnsortedPolygonPoints;
        do
        {
            var ring = _feature.Part(_nextPart++);
            // The holes of a polygon that is not in the tile, or is too small.
            // More rings do not make one that is too large smaller.
            if (outside || _pointCount > most) continue;
            read += ring.Length / 2;
            thinnedAway |= !AddRing(ring);
            outside = ofRoles && _ringCount == 0;
        }
        while (_nextPart < _feature.PartCount && !(ofRoles && _feature.PartIsExterior[_nextPart] == _feature.PartIsExterior[0]));
        if (_pointCount > most) DroppedPolygons++;
        else if (_ringCount > 0) _step = Step.StartFill;
        else if (thinnedAway) DroppedPolygons++;
        return 1 + read;
    }

    // Adds a ring to the polygon, if any of it is in the tile; false when it
    // was too small to keep.
    private bool AddRing(ReadOnlySpan<int> ring)
    {
        Buffers.EnsureCapacityKeeping(ref _points, _pointCount + TileClip.MaxRingPoints(ring.Length / 2));
        var room = MemoryMarshal.Cast<WorldPoint, double>(_points.AsSpan(_pointCount));
        int clipped = TileClip.ClipRing(ring, _extent, room);
        if (clipped < 3) return true;
        int points = PointThinning.ThinRing(room, clipped, _minDistance, _extent);
        if (points == 0) return false;
        if (_ringCount > 0)
        {
            Buffers.EnsureCapacityKeeping(ref _ringStarts, _ringCount);
            _ringStarts[_ringCount - 1] = _pointCount;
        }
        _ringCount++;
        _pointCount += points;
        return true;
    }

    private ReadOnlySpan<WorldPoint> Points => _points.AsSpan(0, _pointCount);

    private ReadOnlySpan<int> RingStarts => _ringStarts.AsSpan(0, _ringCount - 1);

    private long ContinueFill(int workLeft)
    {
        long before = _fill.Work;
        if (_fill.Continue(Points, RingStarts, workLeft))
        {
            if (_fill.TooTangled) DroppedPolygons++;
            else WriteFill();
            _step = Step.Polygon;
        }
        long work = _fill.Work - before;
        if (HasTooManyRecords) Fail(DecodeFailure.TooManyRecords);
        return work;
    }

    private void WriteFill()
    {
        var rule = _style.Rules[_rule];
        var color = _palette[rule.Color];
        // A polygon of points beyond an index's reach is written triangle by
        // triangle: only one of a version 1 layer can be.
        _recordBytes += _fill.Corners.IsEmpty || _pointCount > IndexedTriangles.MaxVertices
            ? _ruleFills[_rule].AddTriangles(_fill.Triangles, _scale, color)
            : _ruleFills[_rule].AddPolygon(Points, _fill.Corners, _scale, color);
        if (!rule.Outline) return;
        for (int r = 0; r < _ringCount; r++) WriteOutline(PolygonFill.Ring(Points, RingStarts, r), color);
    }

    private bool HasTooManyRecords => _recordBytes > DecodeLimits.MaxRecordBytes;

    // Room in one of the streams the features are written to, counted.
    private Span<float> Append(RecordStream<float> stream, int floats)
    {
        _recordBytes += (long)floats * sizeof(float);
        return stream.Append(floats);
    }

    // The ring's edges but those along the tile's own: there the shape goes
    // on in the next tile.
    private void WriteOutline(ReadOnlySpan<WorldPoint> ring, Rgba color)
    {
        var stream = _ruleLines[_rule];
        var from = ring[^1];
        foreach (var to in ring)
        {
            if (!IsAlongEdge(from.X, to.X) && !IsAlongEdge(from.Y, to.Y))
            {
                WorldPoint a = _scale.ToWorld(from), b = _scale.ToWorld(to);
                LineRecord.Write(Append(stream, LineRecord.Floats), (float)a.X, (float)a.Y, (float)b.X, (float)b.Y, 0, OutlinePx, 0, 0, color);
            }
            from = to;
        }
    }

    private bool IsAlongEdge(double from, double to) => from == to && (from == 0 || from == _extent);

    // Writes the feature's next lines.
    private int NextLines()
    {
        int read = 0;
        while (_nextPart < _feature.PartCount && read < LinePointsPerStep)
        {
            var line = _feature.Part(_nextPart++);
            read += line.Length / 2;
            Buffers.EnsureCapacityDiscarding(ref _points, line.Length / 2);
            _pointCount = 0;
            for (int i = 2; i < line.Length; i += 2)
            {
                double x0 = line[i - 2], y0 = line[i - 1], x1 = line[i], y1 = line[i + 1];
                if (!TileClip.ClipSegment(ref x0, ref y0, ref x1, ref y1, _extent)) continue;
                WorldPoint from = new(x0, y0), to = new(x1, y1);
                // Where the line came back into the tile, the next piece
                // starts.
                if (_pointCount > 0 && _points[_pointCount - 1] != from) WritePiece();
                if (_pointCount == 0) _points[_pointCount++] = from;
                if (to != from) _points[_pointCount++] = to;
            }
            WritePiece();
        }
        if (_nextPart == _feature.PartCount) _step = Step.Feature;
        if (HasTooManyRecords) Fail(DecodeFailure.TooManyRecords);
        return read;
    }

    // Writes the points gathered as one line, and forgets them.
    private void WritePiece()
    {
        var points = _points.AsSpan(0, _pointCount);
        int left = PointThinning.ThinLine(MemoryMarshal.Cast<WorldPoint, double>(points), _pointCount, _minDistance, _extent);
        _pointCount = 0;
        points = points[..left];
        // A loop too small to see is left with its two equal ends.
        if (left < 2 || left == 2 && points[0] == points[1]) return;
        foreach (ref var p in points) p = _scale.ToWorld(p);
        var rule = _style.Rules[_rule];
        float width = rule.Width.At(_dataZoom);
        WriteLine(points, _ruleLines[_rule], width, rule, rule.Color);
        if (rule.Part == StylePart.Casing) WriteLine(points, _casings, width + rule.CasingExtraPx, rule, rule.CasingColor);
    }

    private void WriteLine(ReadOnlySpan<WorldPoint> points, RecordStream<float> into, float width, in StyleRule rule, PaletteColor color) =>
        Polylines.WriteRecords(points, default, width, rule.DashPx, rule.GapPx, _palette[color], Append(into, (points.Length - 1) * LineRecord.Floats));

    // Joins the rules' records to the tile's streams, top first.
    private int Join()
    {
        foreach (int rule in _style.FillWriteOrder)
        {
            if (_style.Rules[rule].Layer.Length == 0) WriteBackground(rule);
            _fills.Add(_ruleFills[rule]);
        }
        _fills.CloseBatch();
        foreach (int rule in _style.LineWriteOrder)
        {
            var records = _ruleLines[rule].Items;
            records.CopyTo(_lines.Append(records.Length));
        }
        GiveUpPolygonRoom();
        _step = Step.Done;
        return _fills.Floats + _lines.Count;
    }

    // A quad over the tile, a square of one unit.
    private void WriteBackground(int rule)
    {
        var style = _style.Rules[rule];
        if (_dataZoom < style.MinZoom || _dataZoom > style.MaxZoom) return;
        WorldPoint northWest = new(0, 0), northEast = new(1, 0), southEast = new(1, 1), southWest = new(0, 1);
        _ruleFills[rule].AddTriangles([northWest, northEast, southEast, northWest, southEast, southWest], new TileScale(1, _tileSize), _palette[style.Color]);
    }
}
