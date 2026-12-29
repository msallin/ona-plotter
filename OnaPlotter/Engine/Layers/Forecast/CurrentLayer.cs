using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Forecast;

/// <summary>The current over the chart: its arrows (<see cref="FlowLayer"/>)
/// and the drift beside them (<see cref="DriftFigures"/>).</summary>
internal sealed class CurrentLayer : ICurrentLayer, IDisposable
{
    public CurrentLayer(GlEngineHost host, GlyphAtlas glyphs, LowerLabels? above, IVersionedObstacles? around = null)
    {
        Arrows = new FlowLayer(host, CurrentArrows.Look, FlowLayer.CurrentOrder);
        Figures = new DriftFigures(host, Arrows, glyphs, above, around);
    }

    internal FlowLayer Arrows { get; }

    internal DriftFigures Figures { get; }

    public void Set(IReadOnlyList<FlowSymbol> symbols)
    {
        Arrows.Set(symbols);
        Figures.Update();
    }

    public void Clear() => Set([]);

    public void SetUnits(UnitSystem units) => Figures.SetUnit(units.Speed);

    public void Dispose()
    {
        Arrows.Dispose();
        Figures.Dispose();
    }
}
