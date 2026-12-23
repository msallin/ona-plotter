using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// The pin on a place-search result (<c>.search-pin-dot</c>): the view's
/// <see cref="ViewLayer.SearchPin"/>, drawn as a dot in a halo that pulses
/// six times when it is set (<c>search-pin-pulse</c>; still under the
/// system's reduced motion) and then rests. It takes no pointer. Frames are
/// asked for only while it pulses on screen. Allocation free per frame.
/// </summary>
internal sealed class SearchPinLayer : IFrameStage, IDisposable
{
    /// <summary>Draw order in <see cref="SceneSlot.Icons"/>: over every mark,
    /// under the own boat and an MOB.</summary>
    public const int Order = 700;

    public const float SizePx = 14;
    public const string StrokeToken = "var(--sk-accent, #38bdf8)";

    /// <summary>One pulse, and how many (<c>1.4s ease-in-out 6</c>).</summary>
    public const double PulseMs = 1400;
    public const int Pulses = 6;

    // The keyframe at half a pulse: scale 1.15, opacity 0.8.
    private const double PulseScale = 0.15;
    private const double PulseFade = 0.2;

    private readonly GlEngineHost _host;
    private readonly ViewLayer _view;
    private readonly ThemeColors _colors;
    private readonly AtlasSprite _sprite;
    private readonly BatchHandle _batch;
    private readonly float[] _record = new float[QuadRecord.Floats];
    private long _pinVersion;
    private long _cameraVersion = -1;
    private long _atlasVersion = -1;
    // Cleared once written: a frame that fails is run again.
    private bool _dirty;
    private bool _pulsing;
    private double _start;
    private bool _disposed;

    /// <param name="host">The chart's engine.</param>
    /// <param name="glyphs">The label atlas attached to it (theme changes).</param>
    /// <param name="view">The view, whose place search sets the pin.</param>
    public SearchPinLayer(GlEngineHost host, GlyphAtlas glyphs, ViewLayer view)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _view = view ?? throw new ArgumentNullException(nameof(view));
        _colors = new ThemeColors(host, glyphs, OnColors, StrokeToken);
        _batch = host.Scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
        _sprite = new AtlasSprite(host.Atlas);
        // Up front, so the pin is drawn in the frame it is set.
        _sprite.Ask(Look);
        host.AddStage(FramePhase.Layers, this);
    }

    /// <summary>The pin's batch (tests).</summary>
    internal BatchHandle Batch => _batch;

    /// <summary>Whether the pin still pulses (tests).</summary>
    internal bool IsPulsing => _pulsing;

    private SpriteSpec Look => new(SpriteShape.SearchPin, SizePx, 0, Rgba.White, _colors[0]);

    private void OnColors()
    {
        _sprite.Ask(Look);
        _dirty = true;
    }

    // The Layers phase.
    void IFrameStage.Run(double t)
    {
        if (_view.SearchPinVersion != _pinVersion)
        {
            _dirty = true;
            _start = t;
            _pulsing = _view.SearchPin is not null && !_host.Bridge.PrefersReducedMotion();
            _pinVersion = _view.SearchPinVersion;
        }
        if (_view.SearchPin is not { } pin)
        {
            if (_dirty) _host.Scene.Remove(_batch);
            _dirty = false;
            return;
        }
        var camera = _host.Camera;
        var atlas = _host.Atlas;
        _dirty |= camera.Version != _cameraVersion || atlas.Version != _atlasVersion;
        double pulse = 0;
        if (_pulsing)
        {
            double p = (t - _start) / PulseMs;
            _dirty = true;
            if (p >= Pulses) _pulsing = false;
            else pulse = Pulse(p - Math.Floor(p));
        }
        if (!_dirty) return;
        // The dot is its own origin: a pan writes nothing new.
        var at = WorldWrap.NearView(pin, camera);
        var rect = _sprite.Rect;
        if (rect.IsEmpty)
        {
            _host.Scene.Remove(_batch);
        }
        else
        {
            float scale = (float)(1 + PulseScale * pulse);
            QuadRecord.WriteSprite(_record, 0, 0, rect with { WidthPx = rect.WidthPx * scale, HeightPx = rect.HeightPx * scale },
                0, 0, 0, northUp: false, Rgba.White.WithOpacity(1 - PulseFade * pulse));
            _host.Scene.Set(_batch, at, _record, Order);
        }
        _dirty = false;
        _cameraVersion = camera.Version;
        _atlasVersion = atlas.Version;
        // Off screen it needs no frames of its own; a camera that brings it
        // back runs this again.
        if (_pulsing && IsOnScreen(at)) _host.RequestFrame();
    }

    /// <summary>How far into the keyframe a pulse is at <paramref name="p"/>
    /// of it: 0 at both ends, 1 half way, each half eased in and out.</summary>
    internal static double Pulse(double p) => Easing.CubicBezier(p < 0.5 ? 2 * p : 2 - 2 * p, 0.42, 0, 0.58, 1);

    private bool IsOnScreen(WorldPoint at)
    {
        var camera = _host.Camera;
        var screen = camera.WorldToScreen(at);
        return screen.X > -SizePx && screen.X < camera.ViewportWidth + SizePx
            && screen.Y > -SizePx && screen.Y < camera.ViewportHeight + SizePx;
    }

    /// <summary>Takes the pin off the engine. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.RemoveStage(FramePhase.Layers, this);
        _colors.Dispose();
        _host.Scene.Destroy(_batch);
        _host.RequestFrame();
    }
}
