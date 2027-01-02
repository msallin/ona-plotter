using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Editing;

/// <summary>The polygon being edited (<see cref="PolygonEditSession"/>):
/// numbered handles, a dashed line between two of them, and from three on
/// the closed outline, read (<see cref="RegionRing"/>) and filled by the
/// even-odd rule as the region saved from it is.</summary>
internal sealed class PolygonEditTool : EditTool
{
    public const float LineWidthPx = 2;
    public const float LineDashPx = 6;
    public const float LineGapPx = 4;
    public const double OpenOpacity = 0.8;
    public const double FillOpacity = 0.18;

    // Above every saved region.
    private const int FillOrder = 1000;

    private readonly PolygonEditSession _polygon;
    private readonly HandleSprites _handles;
    private readonly RecordBuffer _fillRecords = new();
    private readonly PolygonFill _fill = new();
    // The vertices, their longitudes as the ring runs.
    private PolygonVertex[] _unwrapped = [];
    // The fill, three corners a triangle, before the shape's shift.
    private WorldPoint[] _corners = [];
    private int _cornerCount;

    public PolygonEditTool(GlEngineHost host, GlyphAtlas glyphs, PolygonEditSession polygon, int order)
        : base(host, glyphs, polygon, SceneSlot.EditHandles, order, EditLook.HandleToken, EditLook.HandleRingToken)
    {
        _polygon = polygon;
        _handles = new HandleSprites(host);
        AskSprites();
        FillBatch = host.Scene.Create(SceneSlot.Regions, BatchKind.Triangles);
    }

    public BatchHandle FillBatch { get; }

    protected override float HandlePx => EditLook.HandlePx;
    // A tap anywhere but on a handle adds the next vertex.
    protected override float LineTargetPx => 0;
    protected override GhostLook Ghost => _handles.Ghost(_handles.Color);

    protected override void TakeVertices()
    {
        var reader = new RegionRing.Reader();
        var vertices = _polygon.Vertices;
        foreach (var v in vertices) reader.Add(v.Lat, v.Lon);
        var reading = reader.Ring;
        if (_unwrapped.Length < vertices.Length) _unwrapped = new PolygonVertex[2 * vertices.Length];
        double turn = 0;
        for (int i = 0; i < vertices.Length; i++)
        {
            if (i > 0) turn += reading.Turn(vertices[i].Lon, vertices[i - 1].Lon);
            _unwrapped[i] = new PolygonVertex(vertices[i].Lat, vertices[i].Lon + turn);
        }
        Shape.Set<PolygonVertex>(_unwrapped.AsSpan(0, vertices.Length), asGiven: true);
        // Cut once per edit, not each time it is drawn. One too tangled to
        // fill keeps its outline.
        var corners = _polygon.Shape == PolygonEditShape.Polygon ? _fill.Triangulate(Shape.World, [], out _) : [];
        if (_corners.Length < corners.Length) _corners = new WorldPoint[2 * corners.Length];
        corners.CopyTo(_corners);
        _cornerCount = corners.Length;
    }

    protected override void DrawBelow(WorldPoint origin)
    {
        _fillRecords.Clear(origin);
        _fillRecords.Triangles(_corners.AsSpan(0, _cornerCount), Shape.Shift, _handles.Color.WithOpacity(FillOpacity));
        _fillRecords.Commit(Host.Scene, FillBatch, FillOrder);
    }

    protected override void DrawLine(RecordBuffer records)
    {
        bool closed = _polygon.Shape == PolygonEditShape.Polygon;
        records.Path(Shape, closed, LineWidthPx, LineDashPx, LineGapPx,
            closed ? _handles.Color : _handles.Color.WithOpacity(OpenOpacity));
    }

    protected override void DrawHandle(RecordBuffer records, int index, WorldPoint at) => _handles.Draw(records, at);

    protected override void AskSprites() => _handles.Ask(Colors[0], Colors[1]);

    public override void Dispose()
    {
        base.Dispose();
        Host.Scene.Destroy(FillBatch);
    }
}
