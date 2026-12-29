using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Forecast;

/// <summary>
/// A flow over the chart, a symbol at each position it is given
/// (<see cref="IFlowLayer"/>). One class for every kind of flow: the
/// <see cref="IFlowLook"/> says what a symbol looks like, and who sets the
/// symbols where they come from.
///
/// <para>One quad batch in <see cref="SceneSlot.Forecast"/>, over the charts
/// and under the radar and everything the helm steers by. Its colours are CSS
/// tokens (<see cref="ThemeColors"/>), so no slot filter touches it at
/// night. It takes no taps and has no labels.</para>
///
/// <para>The batch is written relative to an origin near the camera
/// (<see cref="CameraOrigin"/>), each symbol in the world copy the camera
/// shows, and again only when the symbols, the origin, a world copy or the
/// sprite atlas changed. A push of what is drawn already costs a comparison;
/// a push with other values at the same positions (another hour) projects
/// nothing. Allocates nothing once its buffers have grown. Not thread
/// safe: the frame loop and the page share the one WASM thread.</para>
/// </summary>
internal sealed class FlowLayer : IFlowLayer, IFrameStage, IDisposable
{
    /// <summary>Draw order of the current in <see cref="SceneSlot.Forecast"/>,
    /// under the wind; its figures take the next one.</summary>
    public const int CurrentOrder = 0;

    /// <summary>Draw order of the wind.</summary>
    public const int WindOrder = 10;

    private readonly GlEngineHost _host;
    private readonly IFlowLook _look;
    private readonly int _order;
    private readonly ThemeColors _colors;
    private readonly CameraOrigin _origin = new();
    private readonly Dictionary<SpriteShape, Sprite> _sprites = [];

    private Mark[] _marks = [];
    private int _count;
    private float[] _records = [];
    private DrawnCopies _copies;
    private int _theme;
    private bool _dirty;
    private long _cameraVersion = -1;
    private long _atlasVersion = -1;
    private bool _disposed;

    public FlowLayer(GlEngineHost host, IFlowLook look, int order)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _look = look ?? throw new ArgumentNullException(nameof(look));
        _order = order;
        _copies.Clear();
        Batch = host.Scene.Create(SceneSlot.Forecast, BatchKind.TexturedQuads);
        _colors = new ThemeColors(host, Recolour, look.InkToken, look.HaloToken);
        host.AddStage(FramePhase.Layers, this);
    }

    /// <summary>The symbols on the chart.</summary>
    public int Count => _count;

    /// <summary>Changes whenever what is drawn does: a place or a look.</summary>
    public long MarksVersion { get; private set; }

    /// <summary>Changes with <see cref="MarksVersion"/>, and when only a speed
    /// does, which the symbol may not show.</summary>
    public long SymbolsVersion { get; private set; }

    /// <summary>One of them: where it stands, and what it is drawn as.</summary>
    public (WorldPoint World, FlowMark Look) MarkAt(int i) => (_marks[i].World, _marks[i].Look);

    /// <summary>One of them: its position, in degrees and in the world, what it
    /// is drawn as and how fast it flows.</summary>
    public (double Lat, double Lon, WorldPoint World, FlowMark Look, float SpeedMs) SymbolAt(int i)
    {
        ref readonly var mark = ref _marks[i];
        return (mark.Lat, mark.Lon, mark.World, mark.Look, mark.SpeedMs);
    }

    /// <summary>The symbols' batch (tests).</summary>
    internal BatchHandle Batch { get; }

    public void Set(IReadOnlyList<FlowSymbol> symbols)
    {
        if (_disposed) return;
        Buffers.EnsureCapacityKeeping(ref _marks, symbols.Count);
        int n = 0;
        bool changed = false;
        bool speedChanged = false;
        // By index: a foreach over the interface allocates its enumerator.
        for (int i = 0; i < symbols.Count; i++)
        {
            var symbol = symbols[i];
            if (!IsDrawn(symbol, _look, out var look)) continue;
            ref var mark = ref _marks[n];
            bool held = n++ < _count;
            if (!held || mark.Lat != symbol.Lat || mark.Lon != symbol.Lon)
            {
                var world = Projection.ToWorld(symbol.Lat, symbol.Lon);
                (mark.Lat, mark.Lon, mark.World) = (symbol.Lat, symbol.Lon, new WorldPoint(Projection.WrapX(world.X), world.Y));
                changed = true;
            }
            if (!held || mark.SpeedMs != symbol.SpeedMs)
            {
                mark.SpeedMs = symbol.SpeedMs;
                speedChanged = true;
            }
            if (held && mark.Look == look) continue;
            mark.Look = look;
            mark.Sprite = SpriteOf(look.Shape);
            changed = true;
        }
        changed |= n != _count;
        _count = n;
        if (changed || speedChanged) SymbolsVersion++;
        if (!changed) return;
        MarksVersion++;
        _dirty = true;
        _host.RequestFrame();
    }

    public void Clear() => Set([]);

    /// <summary>Whether a symbol is on the chart, and as what.</summary>
    internal static bool IsDrawn(in FlowSymbol symbol, IFlowLook look, out FlowMark mark)
    {
        mark = default;
        if (!double.IsFinite(symbol.Lat) || !double.IsFinite(symbol.Lon) || !float.IsFinite(symbol.SpeedMs)) return false;
        if (look.MarkOf(symbol) is not { } drawn) return false;
        mark = drawn;
        return true;
    }

    void IFrameStage.Run(double t)
    {
        var camera = _host.Camera;
        if (_count > 0 && camera.Version != _cameraVersion)
        {
            _cameraVersion = camera.Version;
            if (_origin.Update(camera) || CopiesMoved(camera)) _dirty = true;
        }
        long atlas = _host.Atlas.Version;
        if (!_dirty && (_count == 0 || atlas == _atlasVersion)) return;
        Write(camera);
        // Marked done after it was done: a frame that fails is run again.
        _dirty = false;
        _atlasVersion = atlas;
    }

    // Whether the camera shows a drawn symbol in another world copy than the
    // one it was written in.
    private bool CopiesMoved(MapCamera camera)
    {
        if (!_copies.MayMove(camera)) return false;
        for (int i = 0; i < _count; i++)
        {
            if (WorldWrap.NearView(_marks[i].World, camera).X != _marks[i].DrawnX) return true;
        }
        return false;
    }

    private void Write(MapCamera camera)
    {
        var origin = _origin.Value;
        Buffers.EnsureCapacityDiscarding(ref _records, _count * QuadRecord.Floats);
        _copies.Clear();
        int n = 0;
        for (int i = 0; i < _count; i++)
        {
            ref var mark = ref _marks[i];
            var at = WorldWrap.NearView(mark.World, camera);
            mark.DrawnX = at.X;
            _copies.Add(at.X);
            var rect = mark.Sprite.Atlas.Rect;
            if (rect.IsEmpty) continue;
            if (mark.Look.Mirrored) rect = rect with { U0 = rect.U1, U1 = rect.U0 };
            rect = rect with { WidthPx = rect.WidthPx * mark.Look.Scale, HeightPx = rect.HeightPx * mark.Look.Scale };
            QuadRecord.WriteSprite(_records.AsSpan(n++ * QuadRecord.Floats), (float)(at.X - origin.X), (float)(at.Y - origin.Y),
                rect, 0, mark.Look.OffsetYPx, mark.Look.RotationRad, northUp: true, Rgba.White);
        }
        _host.Scene.SetOrRemove(Batch, origin, _records.AsSpan(0, n * QuadRecord.Floats), _order);
    }

    // The sprite of a shape, asked for in the colours of now.
    private Sprite SpriteOf(SpriteShape shape)
    {
        if (!_sprites.TryGetValue(shape, out var sprite)) _sprites.Add(shape, sprite = new Sprite(_host.Atlas));
        if (sprite.Theme != _theme)
        {
            sprite.Atlas.Ask(new SpriteSpec(shape, _look.SizePx, 0, _colors[0], _colors[1]));
            sprite.Theme = _theme;
        }
        return sprite;
    }

    // Only the sprites on the chart: another is asked for when it comes.
    private void Recolour()
    {
        _theme++;
        for (int i = 0; i < _count; i++) SpriteOf(_marks[i].Look.Shape);
        // Colours the atlas has seen do not change its version, which alone
        // would have the batch written.
        _dirty |= _count > 0;
    }

    /// <summary>Takes the layer off the engine. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.RemoveStage(FramePhase.Layers, this);
        _colors.Dispose();
        _host.Scene.Destroy(Batch);
        // The removal reaches the renderer in the next frame.
        _host.RequestFrame();
    }

    private struct Mark
    {
        public double Lat;
        public double Lon;
        public WorldPoint World;
        // The X it was last written at, its world copy included.
        public double DrawnX;
        public FlowMark Look;
        public float SpeedMs;
        public Sprite Sprite;
    }

    private sealed class Sprite(SpriteAtlas atlas)
    {
        public AtlasSprite Atlas { get; } = new(atlas);
        // The theme it was last asked for in.
        public int Theme = -1;
    }
}
