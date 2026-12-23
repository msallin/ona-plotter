using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Regions;

/// <summary>
/// The dashed circle the region editor shows while its centre and radius are
/// set (<c>regionLayer.js</c> <c>setCirclePreview</c>), over the saved
/// regions in <see cref="SceneSlot.Regions"/>. It takes no pointer. A centre
/// or radius that is not finite, or no radius, shows nothing: never the
/// circle of the last good entry.
/// </summary>
internal sealed class CirclePreviewLayer : IFrameStage, IDisposable
{
    public const string ColorToken = "var(--map-current, #a78bfa)";
    public const float WidthPx = 1.6f;
    public const float DashPx = 4;
    public const double FillOpacity = 0.12;

    private readonly GlEngineHost _host;
    private readonly ThemeColors _colors;
    private readonly CircleFigure _circle;
    private bool _shown;
    private double _lat;
    private double _lon;
    private double _radiusMeters;
    private double _radiusWorld;
    private WorldPoint _world;
    private long _cameraVersion = -1;
    private bool _dirty;
    private bool _disposed;

    public CirclePreviewLayer(GlEngineHost host, GlyphAtlas glyphs)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _colors = new ThemeColors(host, glyphs, () => _dirty = _shown, ColorToken);
        _circle = new CircleFigure(host.Scene, SceneSlot.Regions, fillOrder: 1, edgeOrder: 2);
        host.AddStage(FramePhase.Layers, this);
    }

    /// <summary>The circle's batches (tests).</summary>
    internal CircleFigure Circle => _circle;

    /// <summary>Shows the circle, or moves and resizes the one shown.</summary>
    public void Set(double lat, double lon, double radiusMeters)
    {
        if (!double.IsFinite(lat) || !double.IsFinite(lon) || !double.IsFinite(radiusMeters) || radiusMeters <= 0)
        {
            Clear();
            return;
        }
        if (_disposed || _shown && lat == _lat && lon == _lon && radiusMeters == _radiusMeters) return;
        (_lat, _lon, _radiusMeters) = (lat, lon, radiusMeters);
        _world = Projection.ToWorld(lat, lon);
        _radiusWorld = CircleFigure.RadiusWorld(radiusMeters, lat);
        _shown = _dirty = true;
        _host.RequestFrame();
    }

    /// <summary>Takes the circle off the chart.</summary>
    public void Clear()
    {
        if (_disposed || !_shown) return;
        _shown = _dirty = false;
        _circle.Remove();
        _host.RequestFrame();
    }

    // The Layers phase: a new camera may need more chords or another world
    // copy; the figure writes only what changed.
    void IFrameStage.Run(double t)
    {
        var camera = _host.Camera;
        if (!_shown || !_dirty && camera.Version == _cameraVersion) return;
        _circle.Write(new RingStyle(true, _colors[0], WidthPx, DashPx, DashPx, 1, FillOpacity), _radiusWorld,
            CircleFigure.SegmentsFor(_radiusWorld * camera.Scale), WorldWrap.NearView(_world, camera));
        _dirty = false;
        _cameraVersion = camera.Version;
    }

    /// <summary>Takes the circle off the engine. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.RemoveStage(FramePhase.Layers, this);
        _colors.Dispose();
        _circle.Dispose();
        _host.RequestFrame();
    }
}
