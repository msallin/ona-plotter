using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// A destination pulse in <see cref="SceneSlot.Icons"/>
/// (<c>.active-wp-pulse</c>, <see cref="DestinationPulse"/>), the one drawing
/// of it for the course line (<see cref="OwnShip.OwnShipLayer"/>) and the
/// active route's next waypoint (<see cref="Routes.RouteLayer"/>): the 24 px
/// disc in <c>--map-bearing</c> with its 2 px white edge, and the ping ring
/// over it in the bearing colour at 0.9, drawn from a sprite at twice its
/// rest size so no frame upscales it.
/// <para><b>Time.</b> It pings for <see cref="DestinationPulse.AnimationMs"/>
/// of frame time from <see cref="Start"/>, one quad pair rewritten and one
/// frame asked for per frame while it is on screen, then rests. Under
/// reduced motion (read at every start) it is always at rest.</para>
/// Allocation free.
/// </summary>
internal sealed class DestinationPulseMarker : IDisposable
{
    // The ping ring's sprite is drawn at twice the rest ring: outer radius
    // 24 px, stroke 4 px centred on a 44 px circle.
    private const double PingSpriteOuterPx = 2 * DestinationPulse.DotRadiusPx;
    private const double PingSpriteStrokePx = 4;
    private const double PingAlpha = 0.9;

    private readonly GlEngineHost _host;
    private readonly int _order;
    private readonly float[] _records = new float[2 * QuadRecord.Floats];
    private readonly AtlasSprite _dot;
    private readonly AtlasSprite _ping;
    private bool _reducedMotion;
    private bool _startPending;
    private double _startMs;
    private bool _atRest;
    private bool _dirty;
    private bool _disposed;

    /// <param name="host">The chart's engine.</param>
    /// <param name="order">Draw order in <see cref="SceneSlot.Icons"/>.</param>
    public DestinationPulseMarker(GlEngineHost host, int order)
    {
        _host = host;
        _order = order;
        _dot = new AtlasSprite(host.Atlas);
        _ping = new AtlasSprite(host.Atlas);
        _reducedMotion = host.Bridge.PrefersReducedMotion();
        Batch = host.Scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
    }

    public BatchHandle Batch { get; }

    /// <summary>Asks the atlas for the sprites in this colour; a new colour
    /// adds sprites, built in the next frame.</summary>
    public void SetColor(Rgba bearing)
    {
        // The disc: radius 11 with a 2 px white stroke centred on its edge,
        // so the fill shows to 10 px and the edge reaches 12 px.
        _dot.Ask(new SpriteSpec(SpriteShape.Circle, 2 * DestinationPulse.DotRadiusPx - 2, 2, bearing, Rgba.White));
        _ping.Ask(new SpriteSpec(SpriteShape.Circle, 2 * PingSpriteOuterPx - PingSpriteStrokePx, PingSpriteStrokePx,
            Rgba.Transparent, bearing.WithOpacity(PingAlpha)));
        _dirty = true;
    }

    /// <summary>The marker appeared, or moved to another destination: it
    /// pings from the next frame on.</summary>
    public void Start()
    {
        _startPending = _dirty = true;
        _reducedMotion = _host.Bridge.PrefersReducedMotion();
    }

    /// <summary>Its place, opacity, origin or sprites changed: the next
    /// <see cref="Write"/> draws it anew, whatever its animation does.</summary>
    public void Invalidate() => _dirty = true;

    /// <summary>The marker at <paramref name="drawn"/> (its world copy on
    /// screen) relative to <paramref name="origin"/> in the frame at
    /// <paramref name="t"/>, every part's alpha times
    /// <paramref name="opacity"/> (the stop dim); null takes it off.</summary>
    public void Write(double t, WorldPoint? drawn, double opacity, WorldPoint origin)
    {
        if (drawn is not { } at)
        {
            if (!_dirty) return;
            _dirty = false;
            _host.Scene.Remove(Batch);
            return;
        }
        if (_startPending)
        {
            _startPending = false;
            _startMs = t;
            _atRest = false;
        }
        double elapsed = _reducedMotion ? DestinationPulse.AnimationMs : Math.Max(0, t - _startMs);
        if (elapsed < DestinationPulse.AnimationMs)
        {
            var camera = _host.Camera;
            bool seen = camera.IsVisible && OnScreen(camera, at);
            if (seen || _dirty) Draw(at, DestinationPulse.RingAt(elapsed), opacity, origin);
            if (seen) _host.RequestFrame();
        }
        else if (_dirty || !_atRest)
        {
            Draw(at, DestinationPulse.Rest, opacity, origin);
            _atRest = true;
        }
        _dirty = false;
    }

    private void Draw(WorldPoint at, in PulseRing ring, double opacity, WorldPoint origin)
    {
        var dot = _dot.Rect;
        var ping = _ping.Rect;
        if (dot.IsEmpty)
        {
            _host.Scene.Remove(Batch);
            return;
        }
        float x = (float)(at.X - origin.X), y = (float)(at.Y - origin.Y);
        QuadRecord.WriteSprite(_records, x, y, dot, 0, 0, 0, northUp: false, Rgba.White.WithOpacity(opacity));
        int n = 1;
        double ringOpacity = ring.Opacity * opacity;
        if (!ping.IsEmpty && ringOpacity > 0)
        {
            // The sprite's whole box scales with the ring: its stroke and
            // edge padding grow in proportion, as the CSS transform does.
            float k = (float)(ring.OuterRadiusPx / PingSpriteOuterPx);
            var scaled = ping with { WidthPx = ping.WidthPx * k, HeightPx = ping.HeightPx * k };
            QuadRecord.WriteSprite(_records.AsSpan(QuadRecord.Floats), x, y, scaled, 0, 0, 0, northUp: false,
                Rgba.White.WithOpacity(ringOpacity));
            n = 2;
        }
        _host.Scene.Set(Batch, origin, _records.AsSpan(0, n * QuadRecord.Floats), _order);
    }

    // Whether the pulse at its largest reaches the viewport.
    private static bool OnScreen(MapCamera camera, WorldPoint at)
    {
        var s = camera.WorldToScreen(at);
        const double reach = 2 * DestinationPulse.DotRadiusPx;
        return s.X >= -reach && s.Y >= -reach && s.X <= camera.ViewportWidth + reach && s.Y <= camera.ViewportHeight + reach;
    }

    /// <summary>Destroys the batch. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.Scene.Destroy(Batch);
    }
}
