using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Editing;

/// <summary>The route being edited (<see cref="RouteEditSession"/>): a
/// dashed line in <c>--map-current</c>, numbered handles, and each leg's
/// length at its middle up to
/// <see cref="RouteEditSession.MaxLegLabels"/> legs.</summary>
internal sealed class RouteEditTool : EditTool
{
    public const float LineWidthPx = 2.5f;
    public const float LineDashPx = 8;
    public const float LineGapPx = 6;
    public const double LineOpacity = 0.8;

    private readonly RouteEditSession _route;
    private readonly HandleSprites _handles;
    private readonly TextCache<ShownDistance> _legs = new(EditTexts.Distance);
    private Rgba _color;

    public RouteEditTool(GlEngineHost host, GlyphAtlas glyphs, RouteEditSession route, int order)
        : base(host, glyphs, route, SceneSlot.EditHandles, order)
    {
        _route = route;
        _handles = new HandleSprites(host.Atlas);
        ResolveColors();
    }

    protected override float HandlePx => EditLook.HandlePx;
    protected override float LineTargetPx => 40;
    protected override GhostLook Ghost => _handles.Ghost(_color);

    protected override void TakeVertices() => Shape.Set(_route.Vertices);

    protected override void AddLabels()
    {
        if (!_route.ShowsLegLabels) return;
        var meters = _route.LegMeters;
        for (int k = 0; k < meters.Length; k++)
        {
            var a = Shape.Drawn(k);
            var b = Shape.Drawn(k + 1);
            var middle = new WorldPoint((a.X + b.X) / 2, (a.Y + b.Y) / 2);
            if (InRegion(middle))
                AddLabel(middle, 0, 0, LabelAlign.Center, LabelLook.RouteLeg, _legs.Of(k, ShownDistance.Of(meters[k])));
        }
    }

    protected override void DrawLine(RecordBuffer records) =>
        records.Path(Shape, closed: false, LineWidthPx, LineDashPx, LineGapPx, _color.WithOpacity(LineOpacity));

    protected override void DrawHandle(RecordBuffer records, int index, WorldPoint at) => _handles.Draw(records, at);

    protected override bool ResolveColors()
    {
        var was = _color;
        _color = Rgba.FromPacked(Host.Bridge.ResolveColor(EditLook.RouteToken));
        return _color != was;
    }
}
