using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// Draws the buoys, beacons, lights, wrecks, rocks and obstructions of the
/// electronic charts (those whose style <see cref="VectorChartStyle.HasMarks"/>),
/// over every tile, in a slot of their own (<see cref="SceneSlot.ChartMarks"/>).
/// Each is a sprite upright on the screen. They are
/// <see cref="IVersionedObstacles"/> to labels drawn under them.
///
/// <para><b>When.</b> Which marks (<see cref="S57MarkList"/>) is chosen again
/// when what the tiles draw changes, also during a gesture; they are written
/// again then, and when the origin, the theme or the sprite atlas changed.
/// Otherwise a frame costs it a few comparisons. The marks drawn stay until the
/// new ones are written.</para>
///
/// <para><b>A failure</b> of any of this takes the marks off, not the chart: it
/// is logged, <see cref="AreMissing"/> says so, and there are none until every
/// chart with marks was off. A hazard whose sprite the atlas has no room for is
/// said too; the other marks stay.</para>
/// </summary>
public sealed class S57Marks : IFrameStage, IVersionedObstacles, IDisposable
{
    /// <summary>The most looks kept; beyond them a mark is drawn in
    /// grey.</summary>
    internal const int MaxLooks = 512;

    private readonly GlEngineHost _host;
    private readonly ILogger _logger;
    private readonly S57MarkList _list = new();
    private readonly CameraOrigin _origin = new();
    private readonly Dictionary<S57Symbol, AtlasSprite> _looks = [];
    private BatchHandle _batch = BatchHandle.None;
    private float[] _records = [];
    private long _base = -1, _theme = -1, _atlas = -1;
    private long _obstacleVersion;
    private bool _hasFailed, _lacksHazard, _loggedNoRoom, _disposed;

    /// <param name="host">The chart's engine.</param>
    /// <param name="logger">The page's logger.</param>
    public S57Marks(GlEngineHost host, ILogger logger)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        host.AddStage(FramePhase.Layers, this);
    }

    /// <summary>Marks could not be drawn: all of them after a failure, else
    /// hazards the atlas has no room for.</summary>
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
        if (!chosen && !moved && !themed && _host.Atlas.Version == _atlas) return;
        Write();
    }

    // The looks there are in the theme's colours; the hazards' from the first,
    // so that none of them waits for the atlas.
    private void AskLooks()
    {
        for (var shape = S57Shape.WreckDeep; shape <= S57Shape.ObstructionDanger; shape++)
            if (!_looks.ContainsKey(S57Symbol.Of(shape))) _looks.Add(S57Symbol.Of(shape), new AtlasSprite(_host.Atlas));
        foreach (var (symbol, sprite) in _looks) Ask(sprite, symbol);
    }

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
        Buffers.EnsureCapacityDiscarding(ref _records, marks.Length * QuadRecord.Floats);
        int n = 0;
        bool lacksHazard = false;
        foreach (ref readonly var mark in marks)
        {
            // Only its figure shows.
            if (mark.Symbol.Shape == S57Shape.AreaDepth) continue;
            // The atlas has one it does not have yet in the next frame.
            var rect = LookOf(mark.Symbol).Rect;
            if (rect.IsEmpty)
            {
                // With nothing left to build, it found no room for this one.
                lacksHazard |= mark.Symbol.IsHazard && !_host.Atlas.NeedsBuild(_host.Camera.PixelRatioVersion);
                continue;
            }
            QuadRecord.WriteSprite(_records.AsSpan(n++ * QuadRecord.Floats), (float)(mark.At.X - origin.X), (float)(mark.At.Y - origin.Y),
                rect, 0, 0, 0, northUp: false, Rgba.White);
        }
        _atlas = _host.Atlas.Version;
        _lacksHazard = lacksHazard;
        if (lacksHazard && !_loggedNoRoom)
        {
            _loggedNoRoom = true;
            _logger.LogWarning("[chart] the sprite atlas has no room for symbols of hazards of the S-57 charts, which are not drawn");
        }
        _host.Scene.SetOrRemove(_batch, origin, _records.AsSpan(0, n * QuadRecord.Floats), 0);
    }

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
            if (mark.Symbol.Shape == S57Shape.AreaDepth) continue;
            var box = LabelLayout.Symbol(camera.WorldToScreen(mark.At), (float)S57MarkLooks.SizePx(mark.Symbol.Shape), LabelLayout.NoOwner);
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
