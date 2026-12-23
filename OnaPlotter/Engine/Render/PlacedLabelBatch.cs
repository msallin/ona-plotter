using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;

namespace OnaPlotter.Engine.Render;

/// <summary>
/// How a source's placed labels draw beyond their placement, for a layer
/// whose labels belong to symbols it draws itself: a stale AIS target's
/// name fades with its marker, and rides on the marker as drawn this frame
/// rather than where the last placement pass saw it.
/// </summary>
public interface IPlacedLabelStyle
{
    /// <summary>Adjusts the world point <paramref name="label"/> is drawn
    /// from (the placed box keeps its offsets from it; it starts as
    /// <see cref="PlacedLabel.Anchor"/>) and its tint (it starts white).
    /// Called once per label per write; must not allocate.</summary>
    void Style(in PlacedLabel label, ref WorldPoint anchor, ref Rgba tint);
}

/// <summary>
/// Draws what <see cref="LabelPlacer"/> placed for one
/// <see cref="ILabelSource"/>: a quad per label from the
/// <see cref="GlyphAtlas"/> (<see cref="QuadRecord.GlyphTexture"/>),
/// screen-aligned at its placed box, in one batch of
/// <see cref="SceneSlot.Labels"/>, and a leader per label the placer moved
/// off its asked place (<see cref="PlacedLabel.HasLeader"/>), from the
/// anchor to the box, in one line batch of <see cref="SceneSlot.CpaOverlays"/>
/// under the icons. A lane that labels calls <see cref="Write"/> from a
/// <see cref="FramePhase.Labels"/> stage.
///
/// <para><b>Pending labels</b> (contract §5.3): a label the atlas has not
/// measured draws the texture its key drew last while the atlas still holds
/// it, else the look's <see cref="GlyphAtlas.EmptyPill"/>, stretched to the
/// placed box.</para>
///
/// <para><b>When.</b> It rewrites when the placement
/// (<see cref="LabelPlacer.Version"/>), the atlas
/// (<see cref="GlyphAtlas.MetricsVersion"/>) or the batch origin changed,
/// and after <see cref="Invalidate"/>; while a leader is drawn, a camera
/// change rewrites the leaders alone (a leader's far end is in screen
/// space, the quads are not). Otherwise it does nothing; it allocates
/// nothing once its buffers and key maps have grown.</para>
///
/// <para><b>Style.</b> A source given an <see cref="IPlacedLabelStyle"/>
/// moves and tints its labels there; it calls <see cref="Invalidate"/>
/// whenever what that answers changes.</para>
/// </summary>
public sealed class PlacedLabelBatch : IDisposable
{
    private readonly GlEngineHost _host;
    private readonly GlyphAtlas _glyphs;
    private readonly ILabelSource _source;
    private readonly int _order;
    private readonly float _leaderWidthPx;
    private readonly IPlacedLabelStyle? _style;
    // The text each key drew in the last write and in this one, for a
    // pending label's fallback; swapped per write, so keys that left go.
    private Dictionary<long, string> _drew = [];
    private Dictionary<long, string> _drawing = [];
    private float[] _labelRecords = [];
    private float[] _leaderRecords = [];
    private Rgba _leaderColor;
    private WorldPoint _origin;
    private bool _dirty = true;
    private long _placedVersion = -1;
    private long _glyphVersion = -1;
    private long _leaderCameraVersion = -1;
    // The labels that drew a leader in the last full write: which of the
    // placed (valid while the placement version holds) and the anchor its
    // style drew it from.
    private int[] _leaderOf = [];
    private WorldPoint[] _leaderAnchor = [];
    private int _leaderCount;
    private bool _disposed;

    /// <param name="host">The engine, which places labels.</param>
    /// <param name="glyphs">The label atlas attached to it.</param>
    /// <param name="source">The source whose placed labels this draws.</param>
    /// <param name="order">Draw order of both batches in their slots.</param>
    /// <param name="leaderWidthPx">A leader's width, CSS px; 0 for a source
    /// whose labels the placer never moves (no Distress or Danger label):
    /// no leader batch is made.</param>
    /// <param name="leaderColor">A leader's colour.</param>
    /// <param name="style">Moves and tints each label; none draws every
    /// label white at its placed anchor.</param>
    public PlacedLabelBatch(GlEngineHost host, GlyphAtlas glyphs, ILabelSource source, int order, float leaderWidthPx,
        Rgba leaderColor, IPlacedLabelStyle? style = null)
    {
        _style = style;
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _glyphs = glyphs ?? throw new ArgumentNullException(nameof(glyphs));
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _order = order;
        _leaderWidthPx = leaderWidthPx;
        _leaderColor = leaderColor;
        Labels = host.Scene.Create(SceneSlot.Labels, BatchKind.TexturedQuads);
        Leaders = leaderWidthPx > 0 ? host.Scene.Create(SceneSlot.CpaOverlays, BatchKind.Lines) : BatchHandle.None;
    }

    /// <summary>The label quads.</summary>
    public BatchHandle Labels { get; }

    /// <summary>The leaders; <see cref="BatchHandle.None"/> without them.</summary>
    public BatchHandle Leaders { get; }

    /// <summary>The leaders' colour; a change rewrites them.</summary>
    public Rgba LeaderColor
    {
        get => _leaderColor;
        set
        {
            if (value == _leaderColor) return;
            _leaderColor = value;
            Invalidate();
        }
    }

    /// <summary>Rewrites at the next <see cref="Write"/>.</summary>
    public void Invalidate()
    {
        _dirty = true;
        _host.RequestFrame();
    }

    /// <summary>Writes the source's placed labels relative to
    /// <paramref name="origin"/> (a point near the camera, so float offsets
    /// stay exact), when anything they depend on changed.</summary>
    public void Write(WorldPoint origin)
    {
        if (_disposed || _host.Labels is not { } placer) return;
        var camera = _host.Camera;
        if (!_dirty && origin == _origin && placer.Version == _placedVersion && _glyphs.MetricsVersion == _glyphVersion)
        {
            // Only the camera moved: the quads stand, the leaders' far ends
            // (in screen space) move.
            if (_leaderCount > 0 && camera.Version != _leaderCameraVersion) WriteLeaders(placer.Placed, camera);
            return;
        }
        // Until all is written: a frame that fails is run again.
        _dirty = true;
        _origin = origin;
        _placedVersion = placer.Version;
        _glyphVersion = _glyphs.MetricsVersion;
        (_drew, _drawing) = (_drawing, _drew);
        _drawing.Clear();
        var placed = placer.Placed;
        int labels = 0;
        _leaderCount = 0;
        for (int i = 0; i < placed.Length; i++)
        {
            ref readonly var p = ref placed[i];
            if (!ReferenceEquals(p.Source, _source) || !TryRect(p, out var rect)) continue;
            var anchor = p.Anchor;
            var tint = Rgba.White;
            _style?.Style(p, ref anchor, ref tint);
            Grow(ref _labelRecords, (labels + 1) * QuadRecord.Floats);
            QuadRecord.WriteSprite(_labelRecords.AsSpan(labels++ * QuadRecord.Floats), (float)(anchor.X - origin.X),
                (float)(anchor.Y - origin.Y), rect, p.OffsetX + p.Width / 2, p.OffsetY + p.Height / 2, 0,
                northUp: false, tint, QuadRecord.GlyphTexture);
            if (!p.HasLeader || Leaders == BatchHandle.None) continue;
            if (_leaderOf.Length == _leaderCount)
            {
                Array.Resize(ref _leaderOf, Math.Max(4, 2 * _leaderCount));
                Array.Resize(ref _leaderAnchor, _leaderOf.Length);
            }
            _leaderAnchor[_leaderCount] = anchor;
            _leaderOf[_leaderCount++] = i;
        }
        SetOrRemove(Labels, origin, _labelRecords.AsSpan(0, labels * QuadRecord.Floats));
        if (Leaders != BatchHandle.None) WriteLeaders(placed, camera);
        _dirty = false;
    }

    // The leaders of the labels the last full write drew, from each drawn
    // anchor to its box at this camera: only the far end depends on it.
    private void WriteLeaders(ReadOnlySpan<PlacedLabel> placed, MapCamera camera)
    {
        var origin = _origin;
        Grow(ref _leaderRecords, _leaderCount * LineRecord.Floats);
        for (int k = 0; k < _leaderCount; k++)
        {
            ref readonly var p = ref placed[_leaderOf[k]];
            var anchor = _leaderAnchor[k];
            var end = camera.ScreenToWorld(camera.WorldToScreen(anchor) + p.LeaderEnd);
            LineRecord.Write(_leaderRecords.AsSpan(k * LineRecord.Floats), (float)(anchor.X - origin.X),
                (float)(anchor.Y - origin.Y), (float)(end.X - origin.X), (float)(end.Y - origin.Y), 0, _leaderWidthPx,
                0, 0, _leaderColor);
        }
        SetOrRemove(Leaders, origin, _leaderRecords.AsSpan(0, _leaderCount * LineRecord.Floats));
        _leaderCameraVersion = camera.Version;
    }

    // A label's own texture; for a pending one, what its key drew last
    // while the atlas holds it, else the look's empty pill; sized to the box.
    private bool TryRect(in PlacedLabel p, out AtlasRect rect)
    {
        if (!p.IsPending && _glyphs.TryGetRect(p.Text, p.Look, out rect)) _drawing[p.Key] = p.Text;
        else if (_drew.TryGetValue(p.Key, out var last) && _glyphs.TryGetRect(last, p.Look, out rect)) _drawing[p.Key] = last;
        else rect = _glyphs.EmptyPill(p.Look);
        if (rect.IsEmpty) return false;
        rect = rect with { WidthPx = p.Width, HeightPx = p.Height };
        return true;
    }

    private void SetOrRemove(BatchHandle batch, WorldPoint origin, ReadOnlySpan<float> records)
    {
        if (records.IsEmpty) _host.Scene.Remove(batch);
        else _host.Scene.Set(batch, origin, records, _order);
    }

    // Grows the buffer to hold `floats`, keeping the records written so far.
    private static void Grow(ref float[] buffer, int floats)
    {
        if (buffer.Length < floats) Array.Resize(ref buffer, Math.Max(floats, 2 * buffer.Length));
    }

    /// <summary>Destroys both batches. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.Scene.Destroy(Labels);
        if (Leaders != BatchHandle.None) _host.Scene.Destroy(Leaders);
    }
}
