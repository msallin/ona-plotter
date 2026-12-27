using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// Draws the buoys, beacons, lights, wrecks, rocks and obstructions of the
/// electronic charts (those whose style <see cref="VectorChartStyle.HasMarks"/>),
/// over every tile, in a slot of their own (<see cref="SceneSlot.ChartMarks"/>).
/// Each is a sprite upright on the screen. They are
/// <see cref="IVersionedObstacles"/> to labels drawn under them.
///
/// <para><b>Depths.</b> A hazard of known depth is a ring with its figure
/// (<see cref="DepthDigits"/>) in the helm's unit, written right after the ring,
/// so an upper hazard covers a lower one with its figure. Without the sprites it
/// keeps its symbol; the depth of an area shows nothing then.</para>
///
/// <para><b>When.</b> Which marks (<see cref="S57MarkList"/>) is chosen again
/// when what the tiles draw changes, also during a gesture; they are written
/// again then, and when the origin, the theme or the sprite atlas changed.
/// Otherwise a frame costs it a few comparisons. The marks drawn stay until the
/// new ones are written. A new unit writes them again.</para>
///
/// <para><b>A failure</b> of any of this takes the marks off, not the chart: it
/// is logged, <see cref="AreMissing"/> says so, and there are none until every
/// chart with marks was off. A hazard whose sprite the atlas has no room for is
/// said too; the other marks stay.</para>
/// </summary>
public sealed class S57Marks : IFrameStage, IVersionedObstacles, IShowsUnits, IDisposable
{
    /// <summary>The most looks kept; beyond them a mark is drawn in
    /// grey.</summary>
    internal const int MaxLooks = 512;

    private readonly GlEngineHost _host;
    private readonly ILogger _logger;
    private readonly S57MarkList _list = new();
    private readonly CameraOrigin _origin = new();
    private readonly Dictionary<S57Symbol, AtlasSprite> _looks = [];
    // By shape and whether the figure is wide; only those with a ring.
    private readonly AtlasSprite?[] _rings = new AtlasSprite?[2 * ((int)S57Shape.AreaDepth + 1)];
    private readonly DepthDigits _digits;
    private Unit _depth = Unit.Meters;
    private bool _unitChanged;
    private BatchHandle _batch = BatchHandle.None;
    private float[] _records = [];
    private long _base = -1, _theme = -1, _atlas = -1;
    private long _obstacleVersion;
    private bool _hasFailed, _lacksHazard, _loggedNoRoom, _disposed;

    // A figure wider than this takes the wider ring.
    private const float NarrowFigurePx = 18;

    /// <param name="host">The chart's engine.</param>
    /// <param name="logger">The page's logger.</param>
    public S57Marks(GlEngineHost host, ILogger logger)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _digits = new DepthDigits(host.Atlas);
        host.AddStage(FramePhase.Layers, this);
    }

    public void SetUnits(UnitSystem units)
    {
        ArgumentNullException.ThrowIfNull(units);
        if (ReferenceEquals(units.Depth, _depth)) return;
        _depth = units.Depth;
        _unitChanged = true;
        _host.RequestFrame();
    }

    /// <summary>Marks could not be drawn: all of them after a failure, else
    /// hazards or their depths the atlas has no room for.</summary>
    public bool AreMissing => _hasFailed || _lacksHazard;

    /// <summary>Their batch, or none (tests).</summary>
    internal BatchHandle Batch => _batch;

    /// <summary>The marks chosen, the lowest first (tests).</summary>
    internal ReadOnlySpan<ChosenMark> Chosen => _list.Marks;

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
        bool chosen = isNew || _host.Tiles.BaseVersion != _base;
        if (chosen)
        {
            _base = _host.Tiles.BaseVersion;
            _list.Choose(_host.Tiles, _host.VectorTiles);
            _obstacleVersion++;
        }
        if (!chosen && !moved && !themed && !_unitChanged && _host.Atlas.Version == _atlas) return;
        Write();
    }

    // The looks there are in the theme's colours; the hazards' from the first,
    // so that none of them waits for the atlas.
    private void AskLooks()
    {
        for (var shape = S57Shape.WreckDeep; shape <= S57Shape.ObstructionDanger; shape++)
            if (!_looks.ContainsKey(S57Symbol.Of(shape))) _looks.Add(S57Symbol.Of(shape), new AtlasSprite(_host.Atlas));
        foreach (var (symbol, sprite) in _looks) Ask(sprite, symbol);
        _digits.Ask();
        for (int i = 0; i < _rings.Length; i++)
        {
            var shape = (S57Shape)(i / 2);
            if (!HasRing(shape)) continue;
            (_rings[i] ??= new AtlasSprite(_host.Atlas)).Ask(S57MarkLooks.Ring(shape, wide: i % 2 == 1, _host.Theme.IsLight, _host.Theme.IsNight));
        }
    }

    private static bool HasRing(S57Shape shape) => S57Symbols.ShowsDepth(S57Symbol.Of(shape).WithDepth());

    private void Ask(AtlasSprite sprite, S57Symbol symbol) =>
        sprite.Ask(S57MarkLooks.Of(symbol, _host.Theme.IsLight, _host.Theme.IsNight));

    private AtlasSprite LookOf(S57Symbol symbol)
    {
        if (_looks.TryGetValue(symbol, out var sprite)) return sprite;
        if (_looks.Count >= MaxLooks)
        {
            symbol = S57MarkLooks.Plain(symbol);
            if (_looks.TryGetValue(symbol, out sprite)) return sprite;
        }
        sprite = new AtlasSprite(_host.Atlas);
        Ask(sprite, symbol);
        _looks.Add(symbol, sprite);
        return sprite;
    }

    private void Write()
    {
        var origin = _origin.Value;
        var marks = _list.Marks;
        Buffers.EnsureCapacityDiscarding(ref _records, marks.Length * (1 + DepthDigits.MaxQuads) * QuadRecord.Floats);
        bool isLight = _host.Theme.IsLight, isNight = _host.Theme.IsNight, lowers = _depth.LowersTenths;
        bool digits = _digits.IsReady;
        int n = 0;
        bool lacksHazard = false;
        foreach (ref readonly var mark in marks)
        {
            float x = (float)(mark.At.X - origin.X), y = (float)(mark.At.Y - origin.Y);
            var shape = mark.Symbol.Shape;
            if (S57Symbols.ShowsDepth(mark.Symbol))
            {
                var figure = _depth.DepthFigure(mark.DepthM);
                bool wide = DepthDigits.Width(figure, lowers) > NarrowFigurePx;
                var ring = _rings[2 * (int)shape + (wide ? 1 : 0)]!.Rect;
                if (digits && !ring.IsEmpty)
                {
                    Sprite(n++, x, y, ring);
                    n += _digits.Write(_records.AsSpan(n * QuadRecord.Floats), x, y, figure, lowers, S57MarkLooks.RingInk(shape, isLight, isNight));
                    continue;
                }
                lacksHazard |= HasNoRoom();
            }
            // The depth of an area shows nothing without its figure.
            if (shape == S57Shape.AreaDepth) continue;
            // The atlas has one it does not have yet in the next frame.
            var rect = LookOf(mark.Symbol).Rect;
            if (rect.IsEmpty)
            {
                lacksHazard |= mark.Symbol.IsHazard && HasNoRoom();
                continue;
            }
            Sprite(n++, x, y, rect);
        }
        _atlas = _host.Atlas.Version;
        _unitChanged = false;
        _lacksHazard = lacksHazard;
        if (lacksHazard && !_loggedNoRoom)
        {
            _loggedNoRoom = true;
            _logger.LogWarning("[chart] the sprite atlas has no room for symbols or depths of hazards of the S-57 charts, which are not drawn");
        }
        _host.Scene.SetOrRemove(_batch, origin, _records.AsSpan(0, n * QuadRecord.Floats), 0);
    }

    // With nothing left to build, what is not in the atlas found no room.
    private bool HasNoRoom() => !_host.Atlas.NeedsBuild(_host.Camera.PixelRatioVersion);

    private void Sprite(int n, float x, float y, in AtlasRect rect) =>
        QuadRecord.WriteSprite(_records.AsSpan(n * QuadRecord.Floats), x, y, rect, 0, 0, 0, northUp: false, Rgba.White);

    private void Drop()
    {
        _lacksHazard = false;
        if (_batch == BatchHandle.None) return;
        _host.Scene.Destroy(_batch);
        _batch = BatchHandle.None;
        _obstacleVersion++;
    }

    long IVersionedObstacles.ObstacleVersion => _obstacleVersion;

    // The whole box of each sprite in view, though the symbol fills only a part.
    void ILabelObstacles.AddObstaclesTo(LabelGrid grid)
    {
        if (_batch == BatchHandle.None) return;
        var camera = _host.Camera;
        foreach (ref readonly var mark in _list.Marks)
        {
            float size = (float)(S57Symbols.ShowsDepth(mark.Symbol) ? S57MarkLooks.RingPx : S57MarkLooks.SizePx(mark.Symbol.Shape));
            var box = LabelLayout.Symbol(camera.WorldToScreen(mark.At), size, LabelLayout.NoOwner);
            if (LabelLayout.Intersects(box, camera.ViewportWidth, camera.ViewportHeight)) grid.Add(LabelLayout.Padded(box));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.RemoveStage(FramePhase.Layers, this);
        Drop();
    }
}
