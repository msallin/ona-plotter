using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Anchor;

/// <summary>
/// The anchor watch's batches, one per figure, for <see cref="AnchorLayer"/>.
/// The pin and the vectors are in <see cref="SceneSlot.Routes"/> above the
/// own ship's lines, under every marker, as Leaflet draws them as paths in
/// its overlay pane, in Leaflet's order: the pin
/// (<see cref="PinOrder"/>), the circle's fill and edge, the rode line,
/// then the swing trail (<see cref="TrailLines"/>). The move handle is in
/// <see cref="SceneSlot.EditHandles"/>, over everything, as Leaflet's
/// <c>zIndexOffset</c> 10000 keeps it over every marker.
///
/// <para>The pin, the circle, the line and the handle are written relative
/// to the anchor as drawn (its world copy on screen), so a pan changes none
/// of them and the pin is exact at any zoom. The boat end
/// continues from the anchor (<see cref="WorldWrap.Continue"/>). Allocation
/// free once the buffers have grown.</para>
/// </summary>
internal sealed class AnchorFigures : IDisposable
{
    public const int PinOrder = 110;
    public const int RingFillOrder = 111;
    public const int RingEdgeOrder = 112;
    public const int LineOrder = 113;
    public const int TrailOrder = 114;
    public const int HandleOrder = 0;

    private readonly SceneBuffers _scene;
    private readonly float[] _quads = new float[3 * QuadRecord.Floats];
    private readonly float[] _line = new float[LineRecord.Floats];
    private bool _disposed;

    public AnchorFigures(SceneBuffers scene)
    {
        _scene = scene ?? throw new ArgumentNullException(nameof(scene));
        Pin = scene.Create(SceneSlot.Routes, BatchKind.TexturedQuads);
        Ring = new CircleFigure(scene, SceneSlot.Routes, RingFillOrder, RingEdgeOrder);
        Line = scene.Create(SceneSlot.Routes, BatchKind.Lines);
        Trail = new TrailLines(scene, TrailOrder);
        Handle = scene.Create(SceneSlot.EditHandles, BatchKind.TexturedQuads);
    }

    public BatchHandle Pin { get; }

    /// <summary>The watch circle.</summary>
    public CircleFigure Ring { get; }

    public BatchHandle Line { get; }
    public TrailLines Trail { get; }
    public BatchHandle Handle { get; }

    /// <summary>Whether the handle is in the scene: only a drawn handle is
    /// hit.</summary>
    public bool HandleShown { get; private set; }

    /// <summary>The pin at the anchor (<paramref name="origin"/>); nothing
    /// for a sprite not built.</summary>
    public void WritePin(in AtlasRect rect, WorldPoint origin)
    {
        if (rect.IsEmpty)
        {
            _scene.Remove(Pin);
            return;
        }
        QuadRecord.WriteSprite(_quads, 0, 0, rect, 0, 0, 0, northUp: false, Rgba.White);
        _scene.Set(Pin, origin, _quads.AsSpan(0, QuadRecord.Floats), PinOrder);
    }

    /// <summary>The dashed rode line from <paramref name="boat"/> (any world
    /// copy) to the anchor (<paramref name="origin"/>), its dashes from the
    /// boat as Leaflet draws it; nothing without a boat.</summary>
    public void WriteLine(WorldPoint? boat, WorldPoint origin, Rgba color)
    {
        if (boat is not { } b)
        {
            _scene.Remove(Line);
            return;
        }
        double bx = WorldWrap.Continue(b.X, origin.X);
        LineRecord.Write(_line, (float)(bx - origin.X), (float)(b.Y - origin.Y), 0, 0, 0, AnchorLook.LineWidthPx,
            AnchorLook.LineDashPx, AnchorLook.LineGapPx, color);
        _scene.Set(Line, origin, _line, LineOrder);
    }

    /// <summary>The move handle on the anchor (<paramref name="origin"/>),
    /// or nothing when <paramref name="shown"/> is false or a sprite is not
    /// built.</summary>
    public void WriteHandle(bool shown, in AtlasRect shadow, in AtlasRect disc, in AtlasRect dot, WorldPoint origin)
    {
        HandleShown = shown && !shadow.IsEmpty && !disc.IsEmpty && !dot.IsEmpty;
        if (!HandleShown)
        {
            _scene.Remove(Handle);
            return;
        }
        QuadRecord.WriteSprite(_quads, 0, 0, shadow, 0, 0, 0, northUp: false, Rgba.White);
        QuadRecord.WriteSprite(_quads.AsSpan(QuadRecord.Floats), 0, 0, disc, 0, 0, 0, northUp: false, Rgba.White);
        QuadRecord.WriteSprite(_quads.AsSpan(2 * QuadRecord.Floats), 0, 0, dot, 0, 0, 0, northUp: false, Rgba.White);
        _scene.Set(Handle, origin, _quads, HandleOrder);
    }

    /// <summary>Takes every figure out of the scene, keeping the batches for
    /// a later write.</summary>
    public void RemoveAll()
    {
        _scene.Remove(Pin);
        Ring.Remove();
        _scene.Remove(Line);
        Trail.Remove();
        _scene.Remove(Handle);
        HandleShown = false;
    }

    /// <summary>Destroys the batches. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scene.Destroy(Pin);
        Ring.Dispose();
        _scene.Destroy(Line);
        Trail.Dispose();
        _scene.Destroy(Handle);
        HandleShown = false;
    }
}
