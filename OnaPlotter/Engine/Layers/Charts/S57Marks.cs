using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// Draws the soundings, buoys, beacons, lights, wrecks, rocks and obstructions
/// of the electronic charts (those whose style <see cref="VectorChartStyle.HasMarks"/>),
/// over every tile, in a slot of their own (<see cref="SceneSlot.ChartMarks"/>).
/// Each is a sprite upright on the screen. They are
/// <see cref="IVersionedObstacles"/> to labels drawn under them, and hit
/// (<see cref="IHitSource"/>) where they are drawn; soundings and islets are
/// not. The hazards among them also keep the names of marks and vessels off
/// (<see cref="LabelPlacer.NameObstacles"/>).
///
/// <para><b>Depths.</b> A hazard that shows a depth is a ring with its figure
/// (<see cref="DepthDigits"/>) in the helm's unit, written right after the ring.
/// Without one, or without the sprites, it keeps its symbol; the depth of an
/// area shows nothing then.</para>
///
/// <para><b>Soundings</b> are figures without a symbol, under the marks
/// (<see cref="S57Soundings"/>). Which figures show, of soundings and hazards
/// together, is chosen by <see cref="S57FigureList"/>.</para>
///
/// <para><b>When.</b> Which marks (<see cref="S57MarkList"/>) is chosen again
/// when what may be seen of the charts changes (<see cref="TileLayers.MarksVersion"/>),
/// also during a gesture, and the figures then,
/// when the zoom steps (<see cref="S57FigureList.StepOf"/>), with a new unit and
/// after a turn (<see cref="S57FigureList.TurnStepDeg"/>); both are written
/// again then, and when the origin, the theme or the sprite atlas changed.
/// Otherwise a frame costs it a few comparisons. The marks drawn stay until the
/// new ones are written.</para>
///
/// <para><b>A failure</b> of any of this takes the marks off, not the chart: it
/// is logged, <see cref="AreMissing"/> says so, and there are none until every
/// chart with marks was off. A hazard whose sprite the atlas has no room for is
/// said too; the other marks stay.</para>
/// </summary>
public sealed class S57Marks : IFrameStage, IVersionedObstacles, IHitSource, IShowsUnits, IDisposable
{
    /// <summary>The most looks kept; beyond them a mark is drawn in
    /// grey.</summary>
    internal const int MaxLooks = 512;

    // Past what any symbol or ring reaches from its point, in any direction.
    private const double ReachPx = 48;

    private readonly GlEngineHost _host;
    private readonly ILogger _logger;
    private readonly S57MarkList _list = new();
    private readonly CameraOrigin _origin = new();
    private readonly Dictionary<S57Symbol, AtlasSprite> _looks = [];
    // By shape and whether the figure is wide; only those with a ring.
    private readonly AtlasSprite?[] _rings = new AtlasSprite?[2 * S57Shapes.Count];
    private readonly DepthDigits _digits;
    private readonly S57FigureList _figures = new();
    private readonly S57Soundings _soundings;
    private double _step = double.NaN, _bearing;
    private Unit _depth = Unit.Meters;
    private bool _unitChanged;
    private BatchHandle _batch = BatchHandle.None;
    private float[] _records = [];
    // What was written for each chosen mark covers, about its point; empty for
    // one not drawn.
    private PxBox[] _boxes = [];
    private long _marksSeen = -1, _theme = -1, _atlas = -1;
    private long _obstacleVersion;
    private bool _hasFailed, _lacksSprite, _loggedNoRoom;

    /// <param name="host">The chart's engine.</param>
    /// <param name="logger">The page's logger.</param>
    public S57Marks(GlEngineHost host, ILogger logger)
    {
        _host = host;
        _logger = logger;
        _digits = new DepthDigits(host.Atlas);
        _soundings = new S57Soundings(host.Scene);
        host.AddStage(FramePhase.Layers, this);
        host.AddHitSource(this);
        if (host.Labels is { } labels) labels.NameObstacles = new Hazards(this);
    }

    public void SetUnits(UnitSystem units)
    {
        if (ReferenceEquals(units.Depth, _depth)) return;
        _depth = units.Depth;
        _unitChanged = true;
        _host.RequestFrame();
    }

    /// <summary>The mark of <see cref="Chosen"/> that was hit, false for a
    /// hit on something else.</summary>
    internal bool TryResolveHit(in HitResult hit, out int mark)
    {
        mark = (int)hit.Target.Key;
        // A tile can go before the marks are chosen again; there is nothing to
        // tell of its marks then.
        return hit.IsHit && hit.Target.Batch == _batch && (uint)mark < (uint)Chosen.Length && TryTileOf(mark, out _, out _);
    }

    /// <summary>The tile mark <paramref name="i"/> of <see cref="Chosen"/> is
    /// from.</summary>
    internal TileKey TileOf(int i) => _list.TileOf(_list.Marks[i].Tile);

    /// <summary>All marks of the tile mark <paramref name="i"/> is from, and the
    /// bytes their facts are in (<see cref="S57Mark.Facts"/>); false once the
    /// tile no longer has it.</summary>
    internal bool TryTileOf(int i, out ReadOnlySpan<S57Mark> marks, out ReadOnlySpan<byte> facts)
    {
        var chosen = _list.Marks[i];
        var tile = _host.VectorTiles.FeaturesOf(TileOf(i));
        facts = default;
        marks = tile.Marks;
        if ((uint)chosen.Mark >= (uint)marks.Length || marks[chosen.Mark].Symbol != chosen.Symbol) return false;
        facts = tile.Facts;
        return true;
    }

    /// <summary>The shallower sounding the symbol of hazard <paramref name="i"/>
    /// hides, NaN for none (<see cref="S57FigureList.HiddenSounding"/>).</summary>
    internal float HiddenSounding(int i) => _figures.HiddenSounding(i);

    /// <summary>Counts the choices of marks and figures.</summary>
    internal long ChoiceVersion => _obstacleVersion;

    /// <summary>The batch of the soundings, or none (tests).</summary>
    internal BatchHandle SoundingBatch => _soundings.Batch;

    /// <summary>The soundings chosen (tests).</summary>
    internal ReadOnlySpan<ChosenSounding> Soundings => _figures.Soundings;

    /// <summary>Whether mark <paramref name="i"/> of <see cref="Chosen"/> has
    /// its depth on it (tests).</summary>
    internal bool HasFigure(int i) => _figures.HasFigure(i);

    /// <summary>The depth mark <paramref name="i"/> shows (tests).</summary>
    internal float FigureDepth(int i) => _figures.FigureDepth(i);

    /// <summary>Marks could not be drawn: all of them after a failure, else
    /// hazards or their depths the atlas has no room for.</summary>
    public bool AreMissing => _hasFailed || _lacksSprite;

    /// <summary>Their batch, or none (tests).</summary>
    internal BatchHandle Batch => _batch;

    /// <summary>The marks chosen, the lowest first; none while none are
    /// drawn.</summary>
    internal ReadOnlySpan<ChosenMark> Chosen => _batch == BatchHandle.None ? [] : _list.Marks;

    public void Run(double t)
    {
        if (_batch == BatchHandle.None && !_hasFailed && !_host.Tiles.HasVector) return;
        bool has = false;
        foreach (var layer in _host.Tiles.Layers) has |= layer.Style?.HasMarks == true;
        if (!has)
        {
            _hasFailed = false;
            Drop();
            return;
        }
        if (_hasFailed) return;
        try
        {
            Update();
        }
        catch (Exception ex)
        {
            // First: whatever else fails, this does not run again.
            _hasFailed = true;
            _logger.LogHandledError("[chart] the marks of the S-57 charts are not drawn until those are switched on again", ex);
            Drop();
        }
    }

    private void Update()
    {
        bool isNew = _batch == BatchHandle.None;
        if (isNew) _batch = _host.Scene.Create(SceneSlot.ChartMarks, BatchKind.TexturedQuads);
        var theme = _host.Theme;
        bool themed = isNew || theme.Version != _theme;
        if (themed)
        {
            _theme = theme.Version;
            AskLooks();
        }
        bool moved = _origin.Update(_host.Camera);
        bool chosen = isNew || _host.Tiles.MarksVersion != _marksSeen;
        if (chosen)
        {
            _marksSeen = _host.Tiles.MarksVersion;
            _list.Choose(_host.Tiles, _host.VectorTiles);
        }
        double step = S57FigureList.StepOf(_host.Camera.Zoom), bearing = _host.Camera.BearingDeg;
        if (chosen || step != _step || _unitChanged || Math.Abs(Angle.Delta(_bearing, bearing)) > S57FigureList.TurnStepDeg)
        {
            chosen = true;
            _step = step;
            _bearing = bearing;
            _unitChanged = false;
            _figures.Choose(_host.Tiles, _host.VectorTiles, _list.Marks, step, _depth, bearing);
            _obstacleVersion++;
        }
        if (!chosen && !moved && !themed && _host.Atlas.Version == _atlas) return;
        // Which sprites there are can change what is drawn without a choice.
        if (Write()) _obstacleVersion++;
    }

    // The looks there are in the theme's colours; the hazards' from the first,
    // so that none of them waits for the atlas.
    private void AskLooks()
    {
        for (int i = 0; i < S57Shapes.Count; i++)
        {
            var symbol = S57Symbol.Of((S57Shape)i);
            // The depth of an area is drawn as a ring or not at all.
            if (symbol.IsHazard && symbol.Shape != S57Shape.AreaDepth && !_looks.ContainsKey(symbol))
                _looks.Add(symbol, new AtlasSprite(_host.Atlas));
        }
        foreach (var (symbol, sprite) in _looks) Ask(sprite, symbol);
        _digits.Ask();
        for (int i = 0; i < _rings.Length; i++)
        {
            var shape = (S57Shape)(i / 2);
            if (!HasRing(shape)) continue;
            (_rings[i] ??= new AtlasSprite(_host.Atlas)).Ask(S57MarkLooks.Ring(shape, wide: i % 2 == 1, _host.Theme.Kind));
        }
    }

    private static bool HasRing(S57Shape shape) => S57Symbols.ShowsDepth(S57Symbol.Of(shape).WithDepth());

    private void Ask(AtlasSprite sprite, S57Symbol symbol) =>
        sprite.Ask(S57MarkLooks.Of(symbol, _host.Theme.Kind));

    private AtlasSprite LookOf(S57Symbol symbol)
    {
        // A hazard's look is that of its shape, asked for from the first.
        if (symbol.IsHazard) symbol = S57Symbol.Of(symbol.Shape);
        if (_looks.TryGetValue(symbol, out var sprite)) return sprite;
        if (_looks.Count >= MaxLooks)
        {
            symbol = S57MarkLooks.Plain(symbol.Shape);
            if (_looks.TryGetValue(symbol, out sprite)) return sprite;
        }
        sprite = new AtlasSprite(_host.Atlas);
        Ask(sprite, symbol);
        _looks.Add(symbol, sprite);
        return sprite;
    }

    // Whether what a mark covers changed.
    private bool Write()
    {
        var origin = _origin.Value;
        var marks = _list.Marks;
        Buffers.EnsureCapacityDiscarding(ref _records, marks.Length * (1 + DepthDigits.MaxQuads) * QuadRecord.Floats);
        var kind = _host.Theme.Kind;
        bool lowers = _depth.LowersTenths;
        bool digits = _digits.IsReady;
        Buffers.EnsureCapacityDiscarding(ref _boxes, marks.Length);
        bool boxed = false;
        int n = 0;
        // Soundings cannot be drawn without the digits.
        bool lacksSprite = !digits && !_figures.Soundings.IsEmpty && HasNoRoom();
        for (int i = 0; i < marks.Length; i++)
        {
            ref readonly var mark = ref marks[i];
            float x = (float)(mark.At.X - origin.X), y = (float)(mark.At.Y - origin.Y);
            var shape = mark.Symbol.Shape;
            PxBox box = default;
            if (_figures.HasFigure(i))
            {
                float depth = _figures.FigureDepth(i);
                var figure = _depth.DepthFigure(depth);
                // Over a hazard deeper than the sounding it shows, the ring is a dangerous one.
                var ringShape = depth < mark.DepthM ? Dangerous(shape) : shape;
                var ring = _rings[2 * (int)ringShape + (IsWide(figure) ? 1 : 0)]!.Rect;
                if (digits && !ring.IsEmpty)
                {
                    Sprite(n++, x, y, ring);
                    n += _digits.Write(_records.AsSpan(n * QuadRecord.Floats), x, y, figure, lowers, S57MarkLooks.RingInk(ringShape, kind));
                    box = S57MarkLooks.RingBox(shape, IsWide(figure));
                }
                else lacksSprite |= HasNoRoom();
            }
            // The depth of an area shows nothing without its figure.
            if (box.IsEmpty && shape != S57Shape.AreaDepth)
            {
                // The atlas has one it does not have yet in the next frame.
                var rect = LookOf(mark.Symbol).Rect;
                if (rect.IsEmpty) lacksSprite |= mark.Symbol.IsHazard && HasNoRoom();
                else
                {
                    Sprite(n++, x, y, rect);
                    box = S57MarkLooks.HitBox(shape);
                }
            }
            boxed |= _boxes[i] != box;
            _boxes[i] = box;
        }
        _atlas = _host.Atlas.Version;
        _lacksSprite = lacksSprite;
        if (lacksSprite && !_loggedNoRoom)
        {
            _loggedNoRoom = true;
            _logger.LogWarning("[chart] the sprite atlas has no room for symbols of hazards or depths of the S-57 charts, which are not drawn");
        }
        _host.Scene.SetOrRemove(_batch, origin, _records.AsSpan(0, n * QuadRecord.Floats), 0);
        _soundings.Write(origin, _figures.Soundings, _digits, _depth, kind);
        return boxed;
    }

    // The dangerous one of a deep hazard's family.
    private static S57Shape Dangerous(S57Shape shape) => shape.State() != S57HazardState.Deep ? shape : shape.Family() switch
    {
        S57Family.Wreck => S57Shape.WreckDanger,
        S57Family.Rock => S57Shape.RockDanger,
        _ => S57Shape.ObstructionDanger,
    };

    private bool IsWide(DepthFigure figure) => S57MarkLooks.IsWide(DepthDigits.Width(figure, _depth.LowersTenths));

    // With nothing left to build, what is not in the atlas found no room.
    private bool HasNoRoom() => !_host.Atlas.NeedsBuild(_host.Camera.PixelRatioVersion);

    private void Sprite(int n, float x, float y, in AtlasRect rect) =>
        QuadRecord.WriteSprite(_records.AsSpan(n * QuadRecord.Floats), x, y, rect, 0, 0, 0, northUp: false, Rgba.White);

    private void Drop()
    {
        _lacksSprite = false;
        _soundings.Drop();
        if (_batch == BatchHandle.None) return;
        _host.Scene.Destroy(_batch);
        _batch = BatchHandle.None;
        _obstacleVersion++;
    }

    long IVersionedObstacles.ObstacleVersion => _obstacleVersion;

    // What each symbol, ring and figure covers.
    void ILabelObstacles.AddObstaclesTo(LabelGrid grid)
    {
        if (_batch == BatchHandle.None) return;
        AddMarksTo(grid, hazardsOnly: false);
        var camera = _host.Camera;
        foreach (ref readonly var sounding in _figures.Soundings)
            Obstacle(grid, camera.WorldToScreen(sounding.At), DepthDigits.Box(_depth.DepthFigure(sounding.DepthM), _depth.LowersTenths));
    }

    // What the marks cover, or the hazards among them alone.
    private void AddMarksTo(LabelGrid grid, bool hazardsOnly)
    {
        var camera = _host.Camera;
        var marks = Chosen;
        for (int i = 0; i < marks.Length; i++)
        {
            var box = _boxes[i];
            if (box.IsEmpty || (hazardsOnly && !marks[i].Symbol.IsHazard)) continue;
            Obstacle(grid, camera.WorldToScreen(marks[i].At), box);
        }
    }

    private void Obstacle(LabelGrid grid, ScreenPoint at, in PxBox drawn) =>
        Obstacle(grid, new LabelBox(at.X + drawn.Left, at.Y + drawn.Top, at.X + drawn.Right, at.Y + drawn.Bottom, LabelLayout.NoOwner));

    private void Obstacle(LabelGrid grid, in LabelBox box)
    {
        var camera = _host.Camera;
        if (LabelLayout.Intersects(box, camera.ViewportWidth, camera.ViewportHeight)) grid.Add(LabelLayout.Padded(box));
    }

    // Each drawn mark near the touch, by what it covers; the upper of two
    // equally near ones wins.
    void IHitSource.Test(HitTester tester)
    {
        if (_batch == BatchHandle.None) return;
        var marks = _list.Marks;
        for (int i = 0; i < marks.Length; i++)
        {
            var at = marks[i].At;
            if (!tester.MayReachIcon(at, ReachPx)) continue;
            if (marks[i].Symbol.Shape == S57Shape.Islet) continue;
            var box = _boxes[i];
            if (box.IsEmpty) continue;
            tester.TestIcon(new HitTarget(SceneSlot.ChartMarks, 0, _batch, i), at,
                new IconRect((box.Left + box.Right) / 2, (box.Top + box.Bottom) / 2, box.Right - box.Left, box.Bottom - box.Top));
        }
    }

    public void Dispose()
    {
        _host.RemoveStage(FramePhase.Layers, this);
        _host.RemoveHitSource(this);
        if (_host.Labels is { } labels) labels.NameObstacles = null;
        Drop();
    }

    private sealed class Hazards(S57Marks marks) : IVersionedObstacles
    {
        public long ObstacleVersion => marks._obstacleVersion;

        public void AddObstaclesTo(LabelGrid grid) => marks.AddMarksTo(grid, hazardsOnly: true);
    }
}
