using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// The destination marker in <see cref="SceneSlot.Icons"/>
/// (<c>.active-wp-pulse</c> in <c>app.css</c>), the one drawing of it for the
/// course line (<see cref="OwnShip.OwnShipLayer"/>) and the active route's
/// next waypoint (<see cref="Routes.RouteLayer"/>): a disc in
/// <c>--map-bearing</c> with a 2 px white edge, 24 px over all, in screen
/// pixels. It is steady: it stays on the chart for a whole passage and asks
/// for no frame of its own.
/// <para><b>Deviation from Leaflet.</b> The course-line layer puts the
/// 24 px marker in a 16 px divIcon box anchored at the box's centre, so
/// Leaflet draws it 4 px right of and below the waypoint. Here it is
/// centred.</para>
/// </summary>
internal sealed class DestinationMarker : IDisposable
{
    /// <summary>Outer radius, white edge included.</summary>
    public const double RadiusPx = 12;

    private const double EdgePx = 2;

    private readonly GlEngineHost _host;
    private readonly int _order;
    private readonly float[] _record = new float[QuadRecord.Floats];
    private readonly AtlasSprite _sprite;
    private bool _disposed;

    /// <param name="host">The chart's engine.</param>
    /// <param name="order">Draw order in <see cref="SceneSlot.Icons"/>.</param>
    public DestinationMarker(GlEngineHost host, int order)
    {
        _host = host;
        _order = order;
        _sprite = new AtlasSprite(host.Atlas);
        Batch = host.Scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
    }

    public BatchHandle Batch { get; }

    /// <summary>Asks the atlas for the sprite in this colour; a new colour
    /// adds one, built in the next frame.</summary>
    public void SetColor(Rgba bearing)
    {
        // The stroke is centred on the circle's edge.
        _sprite.Ask(new SpriteSpec(SpriteShape.Circle, 2 * RadiusPx - EdgePx, EdgePx, bearing, Rgba.White));
    }

    /// <summary>The marker at <paramref name="drawn"/> (its world copy on
    /// screen) relative to <paramref name="origin"/>, at
    /// <paramref name="opacity"/> (the stop dim); null takes it off. A sprite
    /// not built yet draws nothing: write it again when the atlas changes.</summary>
    public void Write(WorldPoint? drawn, double opacity, WorldPoint origin)
    {
        var rect = _sprite.Rect;
        if (drawn is not { } at || rect.IsEmpty)
        {
            _host.Scene.Remove(Batch);
            return;
        }
        QuadRecord.WriteSprite(_record, (float)(at.X - origin.X), (float)(at.Y - origin.Y), rect, 0, 0, 0,
            northUp: false, Rgba.White.WithOpacity(opacity));
        _host.Scene.Set(Batch, origin, _record, _order);
    }

    /// <summary>Destroys the batch. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.Scene.Destroy(Batch);
    }
}
