using System.Runtime.InteropServices;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Engine.Vector;

/// <summary>How <see cref="TileGeometryBuilder"/> works.</summary>
/// <param name="ThinPx">Points nearer than this on screen are dropped
/// (<see cref="PointThinning"/>), at the tile's own zoom. A tile of the last
/// data zoom (<see cref="VectorStyle.LastZoom"/>) keeps every point but a
/// repeated one: it is stretched to the deepest zoom, where what was half a
/// pixel is some hundred.</param>
/// <param name="DisplayTilePx">The CSS px a tile is drawn over at its own
/// zoom.</param>
/// <param name="LargePolygonPoints">A polygon of more points waits until
/// large ones are allowed, so a gesture stays smooth.</param>
/// <param name="KeepsEveryPoint">No tile is thinned, at any zoom, for a chart
/// whose coarse tiles are stretched where it has no finer ones.</param>
public sealed record BuilderOptions(
    double ThinPx = 0.5,
    int DisplayTilePx = 512,
    int LargePolygonPoints = 5_000,
    bool KeepsEveryPoint = false);

/// <summary>
/// Turns one indexed tile into what the renderer draws: batches of
/// <see cref="IndexedTriangles"/> and a stream of <see cref="LineRecord"/>s, in
/// world units from the tile's north-west corner. Every feature with a rule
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
    // Of the line that closes the seam between two polygons.
    private const float SeamPx = 1;

    // In tile units, which are whole numbers: drops a point said twice and no
    // other.
    private const double SamePoint = 1e-3;

    // Where the sea is cut inside the tiles, and from which share of a tile's
    // side on an edge there is a cut and not a bit of coast.
    private const int CutTilesZoom = 6;
    private const double LeastCutShare = 1.0 / 64;

    private const long LineBytes = LineRecord.Floats * sizeof(float);

    // The vertices ear cutting may look at per polygon, about 2 ms on a
    // desktop: it is not broken off. No polygon of the heaviest real tiles
    // takes more. One that does is cut into trapezoids, which can be broken
    // off but take twice the memory.
    private const int EarWork = 500_000;

    /// <summary>Points of a feature's lines or dots written per step.</summary>
    internal const int LinePointsPerStep = 5_000;

    // Kept from tile to tile: room for polygons several times the largest
    // real ones, and twice what the heaviest real tiles in a row need for
    // their records.
    private const int KeptPoints = 100_000;
    private const long KeptRecordBytes = 18 * 1024 * 1024;
    private const long KeptOutlineBytes = 8 * 1024 * 1024;

    // What the next step does.
    private enum Step : byte { Idle, Layer, Feature, Lines, Dots, Polygon, StartFill, Fill, Outline, Join, Done }

    private readonly VectorStyle _style;
    private PolygonFill _fill = new(EarWork);
    private readonly BuilderOptions _options;
    private readonly StyleMatcher _matcher;
    private readonly MvtFeatureBuffer _feature = new();

    // The records of each rule, then those of the tile.
    private readonly FillPieces[] _ruleFills;
    private readonly RecordStream<float>[] _ruleLines;
    private readonly TileFills _fills = new();
    private readonly RecordStream<float> _lines = new();

    // The tile.
    private Step _step;
    private int _dataZoom;
    private double _tileSize;
    private StylePalette _palette = null!;
    private int _layerCount;
    private int _pointsDecoded;
    private long _recordBytes;

    // Where it is: the layer, the feature of it that comes next, the part of
    // the current feature that comes next (of dots, the point), and that
    // feature's rule.
    private int _layer;
    private int _extent;
    private TileScale _scale;
    private double _minDistance;
    // Borders this near each other are one, in tile units.
    private double _reach;
    private int _nextFeature;
    private int _nextPart;
    private int _rule;
    // The polygons of the layer whose rules have outlines.
    private readonly PolygonOutlines _outlines = new();
    private readonly TileCoverage _coverage = new();

    // The polygon or line in work, in tile units: its points, and where each
    // ring after the first starts.
    private WorldPoint[] _points = [];
    private int _pointCount;
    private int[] _ringStarts = [];
    private int _ringCount;
    // Its size before it was cut at the tile's edge, for a rule whose outline
    // asks for it.
    private double _twiceArea, _around;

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

    /// <summary><see cref="LineRecord"/>s, outlines of fills and dots
    /// included.</summary>
    public ReadOnlySpan<float> Lines => _step == Step.Done ? _lines.Items : [];

    /// <summary>Whether a part of the tile's own square has no area. A tile at
    /// the edge of the data may have only what reaches over from the next
    /// one, and lines.</summary>
    public bool HasGaps => _step == Step.Done && _coverage.HasGaps;

    /// <summary>Where those parts are (<see cref="TileCoverage.CopyGapsTo"/>);
    /// empty for a tile without.</summary>
    internal ulong[] Gaps()
    {
        if (!HasGaps) return [];
        var gaps = new ulong[TileCoverage.Side];
        _coverage.CopyGapsTo(gaps);
        return gaps;
    }

    /// <summary>The size of the fills and lines together.</summary>
    public long RecordBytes => _step == Step.Done ? sizeof(float) * ((long)_fills.Floats + _lines.Count) : 0;

    /// <summary>The polygons left out because they cross themselves too
    /// often, have more points than <see cref="DecodeLimits"/> allows or are
    /// too small to see.</summary>
    public int DroppedPolygons { get; private set; }

    /// <summary>Those of them that would be seen: too many points, or too often
    /// crossed.</summary>
    public int LostPolygons { get; private set; }

    /// <summary>Starts a tile, dropping one not finished.</summary>
    /// <param name="index">What <see cref="MvtReader.Index"/> found in
    /// it.</param>
    /// <param name="dataZoom">Its zoom, 0 to
    /// <see cref="TilePyramid.MaxTileZoom"/>.</param>
    public void Start(MvtTileIndex index, int dataZoom, StylePalette palette)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(palette);
        ArgumentOutOfRangeException.ThrowIfNegative(dataZoom);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(dataZoom, TilePyramid.MaxTileZoom);
        Reset();
        _dataZoom = dataZoom;
        _tileSize = 1.0 / (1 << dataZoom);
        _palette = palette;
        _layerCount = index.LayerCount;
        foreach (var rule in _style.Rules)
            if (IsBackground(rule)) _coverage.CoverAll();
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
        DroppedPolygons = LostPolygons = 0;
        _pointsDecoded = _layer = _nextFeature = _nextPart = 0;
        _recordBytes = 0;
        ClearRecords();
        _outlines.Clear();
        _coverage.Clear();
        GiveUpPolygonRoom();
    }

    private void ClearRecords()
    {
        long room = _fills.Capacity + _lines.Capacity;
        foreach (var fills in _ruleFills) room += fills.Capacity;
        foreach (var lines in _ruleLines) room += lines.Capacity;
        if (room <= KeptRecordBytes)
        {
            foreach (var fills in _ruleFills) fills.Clear();
            foreach (var lines in _ruleLines) lines.Clear();
            _fills.Clear();
            _lines.Clear();
            return;
        }
        foreach (var fills in _ruleFills) fills.Release();
        foreach (var lines in _ruleLines) lines.Release();
        _fills.Release();
        _lines.Release();
    }

    // The buffers of fills and outlines are as large as the polygons they had.
    private void GiveUpPolygonRoom()
    {
        if (_outlines.Capacity > KeptOutlineBytes) _outlines.Release();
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
            case Step.Dots: return NextDots();
            case Step.Polygon: return NextPolygon();
            case Step.StartFill:
                _fill.Start(Points, RingStarts);
                _step = Step.Fill;
                return _pointCount;
            case Step.Fill: return ContinueFill(workLeft);
            case Step.Outline: return ContinueOutline(workLeft);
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
            _reach = PointThinning.DistanceFor(_options.ThinPx, layer.Extent, _options.DisplayTilePx);
            _minDistance = _dataZoom < _style.LastZoom && !_options.KeepsEveryPoint ? _reach : Math.Min(_reach, SamePoint);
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
            // Two polygons with a border in common are two rings, thinned each
            // on its own (but in a tile of the last data zoom), so their edges
            // are one outline up to this far apart.
            _step = Step.Outline;
            _outlines.Start(_extent, _reach);
            return 1;
        }
        // The points only of what is drawn: most tiles have more of woods and
        // paths than of anything else.
        var failure = MvtGeometry.DecodeTags(tile, index, _layer, _nextFeature++, _feature);
        _rule = failure == DecodeFailure.None ? _matcher.Match(tile, index, _feature) : -1;
        if (_rule >= 0) failure = MvtGeometry.DecodePoints(tile, _feature);
        _pointsDecoded += _feature.PointCount;
        if (failure == DecodeFailure.None && _pointsDecoded > DecodeLimits.MaxPoints) failure = DecodeFailure.TooManyPoints;
        if (failure != DecodeFailure.None) return Fail(failure);
        if (_rule >= 0)
        {
            _nextPart = 0;
            _step = _style.Rules[_rule].Part switch
            {
                StylePart.Fill => Step.Polygon,
                StylePart.Dot => Step.Dots,
                _ => Step.Lines,
            };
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
            // Its dashes run along whole rings, which the fill does not keep.
            if (_style.Rules[_rule].Outline is { IsDashed: true })
            {
                _nextPart = 0;
                _step = Step.Lines;
            }
            else _step = Step.Feature;
            return 0;
        }
        _pointCount = _ringCount = 0;
        _twiceArea = _around = 0;
        bool measures = _style.Rules[_rule].Outline is { FullAtPx: > 0 };
        int read = 0;
        bool thinnedAway = false, ofRoles = _feature.WindingReliable, outside = false;
        int most = ofRoles ? DecodeLimits.MaxPolygonPoints : DecodeLimits.MaxUnsortedPolygonPoints;
        do
        {
            int part = _nextPart++;
            var ring = _feature.Part(part);
            // The holes of a polygon that is not in the tile, or is too small.
            // More rings do not make one that is too large smaller.
            if (outside || _pointCount > most) continue;
            read += ring.Length / 2;
            // Without roles a hole counts as area too: too wide a line, not one
            // too thin for lakes that lie apart.
            if (measures) Measure(part, isHole: ofRoles && _around > 0);
            thinnedAway |= !AddRing(ring);
            outside = ofRoles && _ringCount == 0;
        }
        while (_nextPart < _feature.PartCount && !(ofRoles && _feature.PartIsExterior[_nextPart] == _feature.PartIsExterior[0]));
        if (_pointCount > most) LosePolygon();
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
            if (_fill.TooTangled) LosePolygon();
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
        _coverage.Add(Points, RingStarts, _extent);
        if (rule.Outline is { IsDashed: false } outline) _outlines.Add(_rule, OutlineWidth(outline), Points, RingStarts, firstIsExterior: _feature.WindingReliable);
    }

    private void LosePolygon()
    {
        DroppedPolygons++;
        LostPolygons++;
    }

    // The line's width around the polygon.
    private float OutlineWidth(StyleOutline outline)
    {
        float width = outline.Width.At(_dataZoom);
        if (outline.FullAtPx == 0) return width;
        // A strip's area over half the way around it.
        double meanPx = _twiceArea / _around * _options.DisplayTilePx / _extent;
        return width * (float)Math.Clamp(meanPx / outline.FullAtPx, StyleOutline.LeastShare, 1);
    }

    // Adds a ring as the tile has it to the polygon's size. Not cut at the
    // tile's edge: a lake would be as narrow as the bit of it in the tile, and
    // its shore thinner than in the next.
    private void Measure(int part, bool isHole)
    {
        var ring = _feature.Part(part);
        double around = 0;
        int x = ring[^2], y = ring[^1];
        for (int i = 0; i < ring.Length; i += 2)
        {
            double dx = (double)ring[i] - x, dy = (double)ring[i + 1] - y;
            around += Math.Sqrt(dx * dx + dy * dy);
            (x, y) = (ring[i], ring[i + 1]);
        }
        double twiceArea = Math.Abs((double)_feature.PartTwiceArea[part]);
        _around += around;
        _twiceArea += isHole ? -twiceArea : twiceArea;
    }

    private bool HasTooManyRecords => _recordBytes + _outlines.EdgesLeft * LineBytes > DecodeLimits.MaxRecordBytes;

    // Every polygon of the layer is filled: writes the lines around them, then
    // goes on to the next layer. None is written along the tile's own edges,
    // where the shape goes on in the next tile.
    private long ContinueOutline(int workLeft)
    {
        long left = workLeft;
        while (_outlines.Next(ref left, out var piece))
        {
            if (IsAlongEdge(piece.From.X, piece.To.X) || IsAlongEdge(piece.From.Y, piece.To.Y)) continue;
            var rule = _style.Rules[piece.Rule];
            // Where two polygons meet, triangles leave gaps of a pixel here and
            // there: a line in their own colour closes them.
            var (color, width) = piece.IsShared || rule.Outline!.HasCuts && IsAlongCut(piece.From, piece.To) ? (rule.Color, SeamPx) : (rule.Outline.Color, piece.WidthPx);
            WorldPoint a = _scale.ToWorld(piece.From), b = _scale.ToWorld(piece.To);
            LineRecord.Write(_ruleLines[piece.Rule].Append(LineRecord.Floats), (float)a.X, (float)a.Y, (float)b.X, (float)b.Y, 0, width, 0, 0, _palette[color]);
            _recordBytes += LineBytes;
        }
        if (HasTooManyRecords) Fail(DecodeFailure.TooManyRecords);
        else if (_outlines.IsDone)
        {
            _outlines.Clear();
            _layer++;
            _step = Step.Layer;
        }
        return workLeft - left;
    }

    // OpenStreetMap's sea is made from pieces cut along the borders of the zoom 7
    // tiles, and at zoom 6 a slit is left here and there: up to a unit wide,
    // from the coast far out to sea. A long edge along the middle of a zoom 6
    // tile, or a unit from its border, is one side of it and no shore.
    private bool IsAlongCut(WorldPoint from, WorldPoint to)
    {
        if (_dataZoom != CutTilesZoom) return false;
        double least = _extent * LeastCutShare;
        return IsNearCut(from.X, to.X) && Math.Abs(to.Y - from.Y) >= least || IsNearCut(from.Y, to.Y) && Math.Abs(to.X - from.X) >= least;
    }

    private bool IsNearCut(double from, double to)
    {
        double half = _extent / 2.0, cut = Math.Round(from / half) * half;
        return Math.Abs(from - cut) <= 1 && Math.Abs(to - cut) <= 1;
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
            Buffers.EnsureCapacityDiscarding(ref _points, line.Length / 2 + 1);
            _pointCount = 0;
            // A polygon's ring, of a border or a dashed outline, has no point
            // for its closing edge, and goes on in the next tile where it runs
            // along the edge of this one.
            bool isRing = _feature.Type == MvtGeometryType.Polygon;
            int end = isRing ? line.Length + 2 : line.Length;
            for (int i = 2; i < end; i += 2)
            {
                int next = i % line.Length;
                double x0 = line[i - 2], y0 = line[i - 1], x1 = line[next], y1 = line[next + 1];
                if (!TileClip.ClipSegment(ref x0, ref y0, ref x1, ref y1, _extent)) continue;
                if (isRing && (IsAlongEdge(x0, x1) || IsAlongEdge(y0, y1))) continue;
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

    // Writes the feature's next points: a line without length is a dot. One
    // outside the tile's own square is the next tile's.
    private int NextDots()
    {
        var rule = _style.Rules[_rule];
        float width = rule.Width.At(_dataZoom);
        var color = _palette[rule.Color];
        int end = Math.Min(_feature.PointCount, _nextPart + LinePointsPerStep), read = end - _nextPart;
        for (; _nextPart < end; _nextPart++)
        {
            int x = _feature.Points[2 * _nextPart], y = _feature.Points[2 * _nextPart + 1];
            if (x < 0 || y < 0 || x >= _extent || y >= _extent) continue;
            var at = _scale.ToWorld(new WorldPoint(x, y));
            LineRecord.Write(_ruleLines[_rule].Append(LineRecord.Floats), (float)at.X, (float)at.Y, (float)at.X, (float)at.Y, 0, width, 0, 0, color);
            _recordBytes += LineBytes;
        }
        if (_nextPart == _feature.PointCount) _step = Step.Feature;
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
        var (width, dash, gap, color) = rule.Outline is { } edge
            ? (edge.Width, edge.DashPx, edge.GapPx, edge.Color)
            : (rule.Width, rule.DashPx, rule.GapPx, rule.Color);
        _recordBytes += (left - 1) * LineBytes;
        Polylines.WriteRecords(points, default, width.At(_dataZoom), dash, gap, _palette[color], _ruleLines[_rule].Append((left - 1) * LineRecord.Floats));
    }

    // Joins the rules' records to the tile's streams, top first.
    private int Join()
    {
        foreach (int rule in _style.FillWriteOrder)
        {
            if (IsBackground(_style.Rules[rule])) WriteBackground(rule);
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

    private bool IsBackground(in StyleRule rule) => rule.Layer.Length == 0 && _dataZoom >= rule.MinZoom && _dataZoom <= rule.MaxZoom;

    // A quad over the tile, a square of one unit.
    private void WriteBackground(int rule)
    {
        WorldPoint northWest = new(0, 0), northEast = new(1, 0), southEast = new(1, 1), southWest = new(0, 1);
        _ruleFills[rule].AddTriangles([northWest, northEast, southEast, northWest, southEast, southWest], new TileScale(1, _tileSize), _palette[_style.Rules[rule].Color]);
    }
}
