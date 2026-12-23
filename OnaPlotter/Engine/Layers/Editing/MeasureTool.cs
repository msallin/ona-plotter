using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Editing;

/// <summary>
/// The ruler (<see cref="MeasureSession"/>) in <c>--map-measure</c>: a
/// dashed line per leg and a dot per point, a hollow one for the own boat,
/// and at each leg's end its bearing (in the reference the chart's bearings
/// are shown in), its length and the total. A leg to a boat without a fix is
/// faint and its label has dashes for figures.
/// </summary>
internal sealed class MeasureTool : EditTool
{
    public const float LineWidthPx = 2;
    public const float LineDashPx = 6;
    public const float LineGapPx = 4;
    public const double LineOpacity = 0.85;
    public const double UnknownOpacity = 0.4;

    private const float DotPx = 12;
    private const float DotEdgePx = 1;
    private const float VesselRingPx = 3;
    private const float LabelOffsetPx = 8;
    private const float GhostLabelRisePx = 14;

    private readonly MeasureSession _measure;
    private readonly AtlasSprite _edge, _dot, _vessel;
    private readonly TextCache<ShownLeg> _legs = new(EditTexts.Leg);
    private ShownReference _north = new(NorthReference.True, 0);
    private Rgba _color;

    public MeasureTool(GlEngineHost host, GlyphAtlas glyphs, MeasureSession measure, int order)
        : base(host, glyphs, measure, SceneSlot.Measure, order)
    {
        _measure = measure;
        _edge = new AtlasSprite(host.Atlas);
        _edge.Ask(new SpriteSpec(SpriteShape.Circle, DotPx + DotEdgePx, DotEdgePx, Rgba.Transparent, Rgba.Black.WithOpacity(0.45)));
        _dot = new AtlasSprite(host.Atlas);
        _vessel = new AtlasSprite(host.Atlas);
        ResolveColors();
    }

    /// <summary>The north the legs' bearings are shown in; true when that
    /// changed.</summary>
    public bool SetReference(ShownReference north)
    {
        if (north == _north) return false;
        _north = north;
        TextsChanged();
        return true;
    }

    protected override float HandlePx => DotPx;
    protected override float LineTargetPx => 24;
    protected override bool HasNumbers => false;
    protected override GhostLook Ghost => new(DotPx, null, _color.WithOpacity(EditLook.DeltaOpacity), _color, GhostLabelRisePx);

    public override bool IsDraggable(int index) => _measure.IsDraggable(index);

    protected override void TakeVertices() => Shape.Set(_measure.Points);

    protected override void AddLabels()
    {
        var legs = _measure.Legs;
        for (int k = 0; k < legs.Length; k++)
        {
            var end = Shape.Drawn(k + 1);
            if (InRegion(end))
                AddLabel(end, LabelOffsetPx + TipGapPx, 0, LabelAlign.Right, LabelLook.Measure, _legs.Of(k, ShownLeg.Of(legs[k], _north)));
        }
    }

    // Each leg's dashes start at its beginning, a line of its own.
    protected override void DrawLine(RecordBuffer records)
    {
        var legs = _measure.Legs;
        for (int k = 0; k < legs.Length; k++)
            records.Line(Shape.Drawn(k), Shape.Drawn(k + 1), 0, LineWidthPx, LineDashPx, LineGapPx,
                _color.WithOpacity(legs[k].IsKnown ? LineOpacity : UnknownOpacity));
    }

    protected override void DrawHandle(RecordBuffer records, int index, WorldPoint at)
    {
        records.Sprite(at, _edge.Rect);
        records.Sprite(at, (_measure.Points[index].IsVessel ? _vessel : _dot).Rect);
    }

    protected override bool ResolveColors()
    {
        var was = _color;
        _color = Rgba.FromPacked(Host.Bridge.ResolveColor(EditLook.MeasureToken));
        if (_color == was) return false;
        _dot.Ask(new SpriteSpec(SpriteShape.Circle, DotPx, 0, _color, Rgba.Transparent));
        _vessel.Ask(new SpriteSpec(SpriteShape.Circle, DotPx - VesselRingPx, VesselRingPx, Rgba.Transparent, _color));
        return true;
    }
}
