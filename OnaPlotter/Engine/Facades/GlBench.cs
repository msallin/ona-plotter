using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Services.Bench;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// <see cref="IBenchApi"/> on Engine A: the bake-off scene
/// (<see cref="BenchScript"/>) as engine batches. Icons are one sprite
/// batch (vessel outlines turned to their heading with the map), labels
/// one batch of name pills from the <see cref="GlyphAtlas"/> (screen-aligned,
/// upright under rotation, under their icon; every one drawn, as the
/// Leaflet bench shows every tooltip), the track one <see cref="ChunkedBatch"/>
/// of line records coloured per speed bucket like the own track (2.5 px at
/// 0.8).
/// <para>Every call replaces its whole state. The icon batch is rebuilt in
/// the next frame's layer step (and when the sprite atlas moves); the label
/// batch in that frame's label step, once the glyph atlas has rasterised the
/// names (and when its metrics move).</para>
/// </summary>
public sealed class GlBench : IBenchApi, IFrameStage, ILabelSource
{
    public const double IconSizePx = 20;
    public const float TrackWidthPx = 2.5f;
    public const double TrackOpacity = 0.8;

    /// <summary>Gap between an icon's bottom edge and its label, CSS px.</summary>
    public const double LabelGapPx = 2;

    private static readonly SpriteSpec VesselSprite =
        new(SpriteShape.Vessel, IconSizePx, 1.5, new Rgba(37, 99, 235, 255), Rgba.White);

    private readonly GlEngineHost _host;
    private readonly GlyphAtlas _glyphs;
    private readonly int _order;
    private readonly ChunkedBatch _track;
    private readonly BatchHandle _iconBatch;
    private readonly BatchHandle _labelBatch;
    private double[] _icons = [];
    private int _iconCount;
    private float[] _iconRecords = [];
    private float[] _labelRecords = [];
    private float[] _trackRecords = [];
    private string[] _labels = [];
    private LabelCandidate[] _candidates = [];
    private long _labelVersion;
    private Rgba[]? _palette;
    private bool _iconsDirty;
    private bool _labelsDirty;
    private long _atlasVersion = -1;
    private long _glyphVersion = -1;

    /// <param name="glyphs">The label atlas attached to <paramref name="host"/>.</param>
    /// <param name="order">Draw order of the bench batches in their slots.</param>
    public GlBench(GlEngineHost host, GlyphAtlas glyphs, int order)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _glyphs = glyphs ?? throw new ArgumentNullException(nameof(glyphs));
        _order = order;
        _track = new ChunkedBatch(host.Scene, SceneSlot.Tracks, BatchKind.Lines, LineRecord.Floats);
        _iconBatch = host.Scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
        _labelBatch = host.Scene.Create(SceneSlot.Labels, BatchKind.TexturedQuads);
        _host.AddStage(FramePhase.Layers, this);
        _host.AddStage(FramePhase.Labels, new LabelStage(this));
        _glyphs.AddSource(this);
    }

    // The names as candidates for the glyph atlas alone: every label is
    // drawn, none is placed.
    long ILabelSource.LabelVersion => _labelVersion;

    ReadOnlySpan<LabelCandidate> ILabelSource.LabelCandidates => _candidates;

    int ILabelSource.DangerCount => 0;

    public Task SetBearingAsync(double deg)
    {
        if (double.IsFinite(deg))
        {
            _host.Camera.SetBearing(deg);
            _host.RequestFrame();
        }
        return Task.CompletedTask;
    }

    public Task SetLabelsAsync(string[] labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        // The caller may reuse the array once this returns (IBenchApi).
        _labels = (string[])labels.Clone();
        _candidates = new LabelCandidate[_labels.Length];
        for (int i = 0; i < _labels.Length; i++)
        {
            _labels[i] ??= "";
            _candidates[i] = new LabelCandidate(i, default, 0, 0, LabelAlign.Center, LabelPriority.NamedVessel,
                LabelLook.Name, _labels[i], 0);
        }
        _labelVersion++;
        _labelsDirty = true;
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    public Task SetIconsAsync(double[] packedLatLonHeadingLabelIdx)
    {
        ArgumentNullException.ThrowIfNull(packedLatLonHeadingLabelIdx);
        int count = packedLatLonHeadingLabelIdx.Length / BenchScript.IconStride;
        if (_icons.Length < count * BenchScript.IconStride) _icons = new double[count * BenchScript.IconStride];
        packedLatLonHeadingLabelIdx.AsSpan(0, count * BenchScript.IconStride).CopyTo(_icons);
        _iconCount = count;
        _host.Atlas.Sprite(VesselSprite);
        _iconsDirty = true;
        _labelsDirty = true;
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    public Task SetTrackAsync(double[] lonLat, byte[] bucket)
    {
        ArgumentNullException.ThrowIfNull(lonLat);
        ArgumentNullException.ThrowIfNull(bucket);
        _palette ??= ResolvePalette();
        int points = Math.Min(lonLat.Length / 2, bucket.Length);
        int segments = Math.Max(0, points - 1);
        if (segments == 0)
        {
            _track.Remove();
            _host.RequestFrame();
            return Task.CompletedTask;
        }
        if (_trackRecords.Length < segments * LineRecord.Floats) _trackRecords = new float[segments * LineRecord.Floats];
        var first = Projection.ToWorld(lonLat[1], lonLat[0]);
        var origin = WorldWrap.NearView(first, _host.Camera);
        double length = 0, px = origin.X, py = origin.Y;
        for (int i = 0; i < segments; i++)
        {
            var q = Projection.ToWorld(lonLat[2 * i + 3], lonLat[2 * i + 2]);
            double qx = WorldWrap.Continue(q.X, px);
            var color = _palette[Math.Min(bucket[i], (byte)(_palette.Length - 1))];
            LineRecord.Write(_trackRecords.AsSpan(i * LineRecord.Floats), (float)(px - origin.X), (float)(py - origin.Y),
                (float)(qx - origin.X), (float)(q.Y - origin.Y), (float)length, TrackWidthPx, 0, 0, color);
            length += Math.Sqrt((qx - px) * (qx - px) + (q.Y - py) * (q.Y - py));
            px = qx;
            py = q.Y;
        }
        _track.Set(origin, _trackRecords.AsSpan(0, segments * LineRecord.Floats), order: _order);
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    private Rgba[] ResolvePalette()
    {
        var specs = SpeedColor.PaletteFor(nightMode: false);
        var palette = new Rgba[specs.Length];
        for (int i = 0; i < specs.Length; i++)
            palette[i] = Rgba.FromPacked(_host.Bridge.ResolveColor(specs[i])).WithOpacity(TrackOpacity);
        return palette;
    }

    // The Layers phase: the icon batch, after a change or a sprite atlas
    // rebuild.
    void IFrameStage.Run(double t)
    {
        var atlas = _host.Atlas;
        if (!_iconsDirty && atlas.Version == _atlasVersion) return;
        _iconsDirty = false;
        _atlasVersion = atlas.Version;
        if (_iconCount == 0)
        {
            _host.Scene.Remove(_iconBatch);
            return;
        }
        var vessel = atlas.SpriteRect(atlas.Sprite(VesselSprite));
        int need = _iconCount * QuadRecord.Floats;
        if (_iconRecords.Length < need) _iconRecords = new float[need];
        var origin = Origin();
        int icons = 0;
        for (int i = 0; i < _iconCount && !vessel.IsEmpty; i++)
        {
            var icon = _icons.AsSpan(i * BenchScript.IconStride, BenchScript.IconStride);
            var (x, y) = Local(icon, origin);
            QuadRecord.WriteSprite(_iconRecords.AsSpan(icons++ * QuadRecord.Floats), x, y, vessel, 0, 0,
                (float)(icon[2] * Math.PI / 180), northUp: true, Rgba.White);
        }
        SetOrRemove(_iconBatch, origin, _iconRecords.AsSpan(0, icons * QuadRecord.Floats));
    }

    // The Labels phase: the label batch, after a change or when the glyph
    // atlas added, left out or moved entries.
    private void WriteLabels()
    {
        if (!_labelsDirty && _glyphs.MetricsVersion == _glyphVersion) return;
        _labelsDirty = false;
        _glyphVersion = _glyphs.MetricsVersion;
        if (_iconCount == 0)
        {
            _host.Scene.Remove(_labelBatch);
            return;
        }
        int need = _iconCount * QuadRecord.Floats;
        if (_labelRecords.Length < need) _labelRecords = new float[need];
        var origin = Origin();
        int labels = 0;
        for (int i = 0; i < _iconCount; i++)
        {
            var icon = _icons.AsSpan(i * BenchScript.IconStride, BenchScript.IconStride);
            int index = (int)icon[3];
            if ((uint)index >= (uint)_labels.Length || !_glyphs.TryGetRect(_labels[index], LabelLook.Name, out var label))
                continue;
            var (x, y) = Local(icon, origin);
            float below = (float)(IconSizePx / 2 + LabelGapPx + label.HeightPx / 2);
            QuadRecord.WriteSprite(_labelRecords.AsSpan(labels++ * QuadRecord.Floats), x, y, label, 0, below, 0,
                northUp: false, Rgba.White, QuadRecord.GlyphTexture);
        }
        SetOrRemove(_labelBatch, origin, _labelRecords.AsSpan(0, labels * QuadRecord.Floats));
    }

    // The batches' origin: the first icon's world copy on screen.
    private WorldPoint Origin() => WorldWrap.NearView(Projection.ToWorld(_icons[0], _icons[1]), _host.Camera);

    // An icon relative to the origin, in its own copy on screen (each icon
    // is a feature of its own).
    private (float X, float Y) Local(ReadOnlySpan<double> icon, WorldPoint origin)
    {
        var w = WorldWrap.NearView(Projection.ToWorld(icon[0], icon[1]), _host.Camera);
        return ((float)(w.X - origin.X), (float)(w.Y - origin.Y));
    }

    private sealed class LabelStage(GlBench bench) : IFrameStage
    {
        public void Run(double t) => bench.WriteLabels();
    }

    /// <summary>The icon, label and track batches (tests).</summary>
    internal (BatchHandle Icons, BatchHandle Labels, ChunkedBatch Track) Batches => (_iconBatch, _labelBatch, _track);

    private void SetOrRemove(BatchHandle batch, WorldPoint origin, ReadOnlySpan<float> records)
    {
        if (records.Length == 0) _host.Scene.Remove(batch);
        else _host.Scene.Set(batch, origin, records, _order);
    }
}
