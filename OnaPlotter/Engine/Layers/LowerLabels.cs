using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// The labels of one source in the room the others leave
/// (<see cref="LowerLabelPlacer"/>), and their batch: for what may go when the
/// chart is full and must never cost a vessel, a mark or an alarm its label.
/// The owner calls <see cref="Draw"/> from a <see cref="FramePhase.Labels"/>
/// stage, and hands <see cref="NextWorkMs"/> to the host as an
/// <see cref="IWakeSource"/>.
/// </summary>
internal sealed class LowerLabels : IDisposable
{
    private readonly GlEngineHost _host;
    private readonly ILabelSource _source;
    private readonly GlyphAtlas _glyphs;
    private readonly int _texture;
    private readonly int _order;
    private readonly LowerLabelPlacer _placer;
    private readonly CameraOrigin _origin = new();
    private float[] _records = [];
    // The sizes they were drawn with; below 0 when nothing is drawn.
    private long _drawnSizes = -1;

    /// <param name="host">The chart's engine, which places labels.</param>
    /// <param name="source">The labels.</param>
    /// <param name="glyphs">The atlas that has them.</param>
    /// <param name="texture">That atlas, as the records name it.</param>
    /// <param name="slot">Where they are drawn.</param>
    /// <param name="order">Their draw order in it.</param>
    /// <param name="above">Other lower labels these go around, drawn earlier in
    /// the frame.</param>
    /// <param name="around">Anything else these go around.</param>
    /// <param name="budgetClock">What the time they take is measured on; the
    /// system clock when null.</param>
    public LowerLabels(GlEngineHost host, ILabelSource source, GlyphAtlas glyphs, int texture, SceneSlot slot, int order = 0,
        LowerLabels? above = null, IVersionedObstacles? around = null, TimeProvider? budgetClock = null)
    {
        if (host.Labels is not { } labels) throw new ArgumentException("the engine places no labels", nameof(host));
        _host = host;
        _source = source;
        _glyphs = glyphs;
        _texture = texture;
        _order = order;
        _placer = new LowerLabelPlacer(host.Camera, labels, source, glyphs, above?._placer, around, budgetClock);
        Batch = host.Scene.Create(slot, BatchKind.TexturedQuads);
    }

    /// <summary>The labels' batch (tests).</summary>
    internal BatchHandle Batch { get; }

    /// <summary>The labels on the chart.</summary>
    public ReadOnlySpan<PlacedLabel> Placed => _placer.Placed;

    /// <summary>See <see cref="IWakeSource.NextWakeMs"/>.</summary>
    public double? NextWorkMs => _placer.NextWorkMs;

    /// <summary>Places what there is time for and draws what changed.</summary>
    public void Draw(double t)
    {
        if (_source.LabelCandidates.IsEmpty)
        {
            if (_drawnSizes >= 0) Clear();
            return;
        }
        bool placed = _placer.Tick(t);
        if (_placer.NextWorkMs is 0) _host.RequestFrame();
        bool moved = _origin.Update(_host.Camera);
        if (!placed && !moved && _glyphs.MetricsVersion == _drawnSizes) return;
        Write();
        _drawnSizes = _glyphs.MetricsVersion;
    }

    /// <summary>Takes them off the chart; the next ones are placed at
    /// once.</summary>
    public void Clear()
    {
        _placer.Clear();
        _host.Scene.Remove(Batch);
        _drawnSizes = -1;
    }

    public void Dispose() => _host.Scene.Destroy(Batch);

    private void Write()
    {
        var origin = _origin.Value;
        var labels = _placer.Placed;
        Buffers.EnsureCapacityDiscarding(ref _records, labels.Length * QuadRecord.Floats);
        int n = 0;
        foreach (ref readonly var label in labels)
        {
            // One the texture lost since: the next pass leaves it out too.
            if (!_glyphs.TryGetRect(label.Text, label.Look, out var rect)) continue;
            QuadRecord.WriteSprite(_records.AsSpan(n++ * QuadRecord.Floats), (float)(label.Anchor.X - origin.X), (float)(label.Anchor.Y - origin.Y),
                rect, label.OffsetX + label.Width / 2, label.OffsetY + label.Height / 2, 0, northUp: false, Rgba.White, _texture);
        }
        _host.Scene.SetOrRemove(Batch, origin, _records.AsSpan(0, n * QuadRecord.Floats), _order);
    }
}
