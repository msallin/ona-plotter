using System.Globalization;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Forecast;

/// <summary>
/// The drift of each current as a figure to the right of its arrow, in the
/// helm's unit; the legend says which. They are <see cref="LowerLabels"/>: a
/// figure is drawn where it hides no other label and no arrow and neither a barb
/// of the wind nor a mark of an electronic chart lies over it, and costs none its
/// place, the names of the map included.
/// <para>Symbols equal to the ones before cost a comparison each.</para>
/// </summary>
internal sealed class DriftFigures : ILabelSource, IFrameStage, IWakeSource, IDisposable
{
    // Clear CSS px between the box of the arrow and the figure.
    private const float GapPx = 1;

    // What a dot covers of its sprite's box, CSS px.
    private const float DotPx = 8;

    private readonly GlEngineHost _host;
    private readonly GlyphAtlas _glyphs;
    private readonly LowerLabels _labels;
    // The texts by tenths of the unit: a chart full of currents has a few dozen.
    private readonly Dictionary<int, string> _texts = [];
    private FlowSymbol[] _symbols = [];
    private int _count;
    private LabelCandidate[] _candidates = [];
    private int _candidateCount;
    private Unit _unit = UnitSystem.NauticalMetric.Speed;
    private bool _disposed;

    /// <param name="host">The chart's engine, which places labels.</param>
    /// <param name="glyphs">The label atlas attached to it.</param>
    /// <param name="above">The names of the map, which the figures go
    /// around.</param>
    /// <param name="around">What is drawn over them, which they go around
    /// too.</param>
    public DriftFigures(GlEngineHost host, GlyphAtlas glyphs, LowerLabels? above, IVersionedObstacles? around)
    {
        _host = host;
        _glyphs = glyphs;
        glyphs.AddSource(this);
        _labels = new LowerLabels(host, this, glyphs, QuadRecord.GlyphTexture, SceneSlot.Forecast, FlowLayer.CurrentOrder + 1, above, around);
        host.AddStage(FramePhase.Labels, this);
        host.AddWakeSource(this);
    }

    /// <summary>The figures on the chart (tests).</summary>
    internal ReadOnlySpan<PlacedLabel> Placed => _labels.Placed;

    /// <summary>Their batch (tests).</summary>
    internal BatchHandle Batch => _labels.Batch;

    public long LabelVersion { get; private set; }

    public ReadOnlySpan<LabelCandidate> LabelCandidates => _candidates.AsSpan(0, _candidateCount);

    int ILabelSource.DangerCount => 0;

    double? IWakeSource.NextWakeMs => _labels.NextWorkMs;

    public void Set(IReadOnlyList<FlowSymbol> symbols)
    {
        if (_disposed || IsShown(symbols)) return;
        Buffers.EnsureCapacityDiscarding(ref _symbols, symbols.Count);
        for (int i = 0; i < symbols.Count; i++) _symbols[i] = symbols[i];
        _count = symbols.Count;
        Offer();
    }

    public void SetUnit(Unit unit)
    {
        if (_disposed || ReferenceEquals(unit, _unit)) return;
        _unit = unit;
        _texts.Clear();
        if (_count > 0) Offer();
    }

    void IFrameStage.Run(double t) => _labels.Draw(t);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.RemoveStage(FramePhase.Labels, this);
        _host.RemoveWakeSource(this);
        _glyphs.RemoveSource(this);
        _labels.Dispose();
    }

    private bool IsShown(IReadOnlyList<FlowSymbol> symbols)
    {
        if (symbols.Count != _count) return false;
        for (int i = 0; i < _count; i++)
        {
            if (symbols[i] != _symbols[i]) return false;
        }
        return true;
    }

    private void Offer()
    {
        Buffers.EnsureCapacityDiscarding(ref _candidates, _count);
        int n = 0;
        foreach (ref readonly var symbol in _symbols.AsSpan(0, _count))
        {
            // Those the chart has no arrow for.
            if (!FlowLayer.IsDrawn(symbol, CurrentArrows.Look, out var mark)) continue;
            var at = Projection.ToWorld(symbol.Lat, symbol.Lon);
            float size = CurrentArrows.LongestPx * mark.Scale;
            _candidates[n++] = mark.Shape == SpriteShape.CurrentSlack
                ? LabelCandidate.SymbolOnly(KeyOf(symbol), at, LabelPriority.Place, DotPx)
                : new LabelCandidate(KeyOf(symbol), at, size / 2 + GapPx, 0, LabelAlign.Right, LabelPriority.Place,
                    LabelLook.Drift, TextOf(symbol.SpeedMs), size);
        }
        _candidateCount = n;
        LabelVersion++;
        _host.RequestFrame();
    }

    private string TextOf(double speedMs)
    {
        int tenths = (int)Math.Round(_unit.FromSi(speedMs) * 10, MidpointRounding.AwayFromZero);
        if (!_texts.TryGetValue(tenths, out var text))
            _texts.Add(tenths, text = (tenths / 10.0).ToString("0.0", CultureInfo.InvariantCulture));
        return text;
    }

    // The place, to a ten thousandth of a degree: a figure stays the same one
    // while the time goes on.
    private static long KeyOf(in FlowSymbol symbol) =>
        (long)Math.Round(symbol.Lat * 1e4) * 10_000_000 + (long)Math.Round(symbol.Lon * 1e4);
}
