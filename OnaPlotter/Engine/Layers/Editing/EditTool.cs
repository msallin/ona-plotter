using System.Runtime.InteropServices;
using OnaPlotter.Engine.Layers.Routes;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Editing;

/// <summary>How a drag's start is marked: a dashed ring
/// <paramref name="SizePx"/> across (its fill a sprite), the line from it,
/// and how far above the vertex the distance stands.</summary>
internal readonly record struct GhostLook(float SizePx, AtlasSprite? Fill, Rgba Ring, Rgba Line, float LabelRisePx);

/// <summary>
/// One edit session as drawn and touched: its line, a handle on each vertex,
/// labels, and while a vertex is dragged the ghost where it started, a line
/// from there and how far it is. <see cref="EditLayer"/> runs it and turns
/// gestures into edits; the session (<see cref="IEditSession"/>) holds the
/// geometry, and nothing but the helm's edits changes that.
///
/// <para><b>Frame.</b> <see cref="Place"/> (Layers phase, and before a hit
/// test) takes the session's vertices and the world copy the camera shows,
/// <see cref="OfferLabels"/> hands the labels' texts to the glyph atlas, and
/// <see cref="Draw"/> (Labels phase, the texts then in the atlas) writes the
/// batches. All do nothing while the session, the view's region, the colours
/// and the atlases are as they were: a pan or a turn inside the region
/// writes nothing. Handles and labels are written within the region only:
/// the view, and at least half its diagonal around it.</para>
/// </summary>
internal abstract class EditTool : ILabelSource, IDisposable
{
    /// <summary>With more handles than this near the view their numbers are
    /// left out: they overlap, and would fill the glyph atlas.</summary>
    public const int MaxNumbers = 400;

    /// <summary>Above every CPA overlay in their shared slot.</summary>
    public const int LineOrder = 100;

    /// <summary>The gap between a tooltip and what it points at.</summary>
    protected const float TipGapPx = 6;

    // Half the region's side, in view diagonals, and how much of the view's
    // own size (zoomed in) it may be before it is made anew.
    private const double RegionViews = 1.5;
    private const double RegionMaxZoomIn = 4;

    private readonly IEditSession _session;
    private readonly GlyphAtlas _glyphs;
    private readonly SceneSlot _slot;
    private readonly int _order;
    private readonly RecordBuffer _lineRecords = new(), _guideRecords = new(), _markRecords = new();

    private readonly List<LabelCandidate> _labels = [];
    // The vertices whose handles are in the region; the first labels are
    // their numbers when _numbered.
    private readonly List<int> _shown = [];
    private readonly TextCache<int> _numbers = new(EditTexts.Number);
    private readonly TextCache<ShownDistance> _delta = new(EditTexts.Delta);
    private bool _numbered;

    // The region's centre is the batches' origin, so their float32 offsets
    // stay exact on screen.
    private WorldPoint _center;
    private double _regionHalf, _scale;
    private long _sessionVersion = -1, _cameraVersion = -1, _labelVersion;
    private long _metricsVersion = -1, _atlasVersion = -1;
    // The geometry, the region or a text changed (labels and batches); or
    // only batches are to be written: the lines and what is below them, the
    // sprites and labels.
    private bool _changed, _redrawLines, _redrawMarks;

    /// <param name="host">The engine.</param>
    /// <param name="glyphs">The label atlas.</param>
    /// <param name="session">What is edited.</param>
    /// <param name="slot">Where the handles and labels go.</param>
    /// <param name="order">Which tool is over which, from 0.</param>
    /// <param name="tokens">The theme's colours the tool draws in
    /// (<see cref="Colors"/>). Its constructor calls
    /// <see cref="AskSprites"/> once its sprites are there.</param>
    protected EditTool(GlEngineHost host, GlyphAtlas glyphs, IEditSession session, SceneSlot slot, int order,
        params string[] tokens)
    {
        Host = host;
        _glyphs = glyphs;
        _session = session;
        _slot = slot;
        _order = order;
        LineBatch = host.Scene.Create(SceneSlot.CpaOverlays, BatchKind.Lines);
        GuideBatch = host.Scene.Create(slot, BatchKind.Lines);
        MarkBatch = host.Scene.Create(slot, BatchKind.TexturedQuads);
        Colors = new ThemeColors(host, OnColors, tokens);
        glyphs.AddSource(this);
    }

    /// <summary>The line; the ghost's ring and the line from it; the
    /// ghost's fill, the handles and the labels.</summary>
    public BatchHandle LineBatch { get; }

    /// <inheritdoc cref="LineBatch"/>
    public BatchHandle GuideBatch { get; }

    /// <inheritdoc cref="LineBatch"/>
    public BatchHandle MarkBatch { get; }

    public IEditSession Session => _session;

    /// <summary>The units of the labels.</summary>
    protected UnitSystem Units { get; private set; } = UnitSystem.NauticalMetric;

    public void SetUnits(UnitSystem units)
    {
        if (units == Units) return;
        Units = units;
        TextsChanged();
    }

    protected GlEngineHost Host { get; }

    /// <summary>The colours of the tool's tokens.</summary>
    protected ThemeColors Colors { get; }

    /// <summary>The session's vertices, projected.</summary>
    protected RouteShape Shape { get; } = new();

    long ILabelSource.LabelVersion => _labelVersion;
    ReadOnlySpan<LabelCandidate> ILabelSource.LabelCandidates => CollectionsMarshal.AsSpan(_labels);
    int ILabelSource.DangerCount => 0;

    // --- What a tool is ---------------------------------------------------------------------

    /// <summary>A handle's diameter, CSS px.</summary>
    protected abstract float HandlePx { get; }

    /// <summary>The width around its line where a tap inserts into it, CSS
    /// px; 0 for a line that takes no taps.</summary>
    protected abstract float LineTargetPx { get; }

    protected abstract GhostLook Ghost { get; }

    /// <summary>Whether the handles are numbered.</summary>
    protected virtual bool HasNumbers => true;

    /// <summary>Whether the vertex can be dragged.</summary>
    public virtual bool IsDraggable(int index) => true;

    /// <summary>Gives <see cref="Shape"/> the session's vertices.</summary>
    protected abstract void TakeVertices();

    /// <summary>Adds the tool's own labels (<see cref="AddLabel"/>).</summary>
    protected virtual void AddLabels()
    {
    }

    /// <summary>What the tool draws below its line.</summary>
    protected virtual void DrawBelow(WorldPoint origin)
    {
    }

    protected abstract void DrawLine(RecordBuffer records);

    protected abstract void DrawHandle(RecordBuffer records, int index, WorldPoint at);

    /// <summary>Asks for the sprites in <see cref="Colors"/>.</summary>
    protected virtual void AskSprites()
    {
    }

    private void OnColors()
    {
        AskSprites();
        _redrawLines = _redrawMarks = true;
    }

    // --- Frame ------------------------------------------------------------------------------

    /// <summary>Takes the session's and the camera's changes.</summary>
    public void Place()
    {
        var camera = Host.Camera;
        bool edited = _session.Version != _sessionVersion;
        if (edited)
        {
            _sessionVersion = _session.Version;
            TakeVertices();
            _changed = true;
        }
        if (Shape.Count == 0 || (!edited && camera.Version == _cameraVersion)) return;
        _cameraVersion = camera.Version;
        // The ghost's ring is so many px of ground at this scale.
        if (_session.IsDragging && camera.Scale != _scale) _changed = true;
        _scale = camera.Scale;
        if (MoveRegion(camera) | Shape.Place(camera)) _changed = true;
    }

    /// <summary>The labels of this frame, for the glyph atlas to draw before
    /// <see cref="Draw"/>.</summary>
    public void OfferLabels()
    {
        if (!_changed) return;
        _changed = false;
        _redrawLines = _redrawMarks = true;
        _labelVersion++;
        _labels.Clear();
        _shown.Clear();
        for (int i = 0; i < Shape.Count; i++)
            if (InRegion(Shape.Drawn(i))) _shown.Add(i);
        _numbered = HasNumbers && _shown.Count <= MaxNumbers;
        if (_numbered)
            foreach (int i in _shown) AddLabel(Shape.Drawn(i), 0, 0, LabelAlign.Center, LabelLook.EditNumber, _numbers.Of(i, i));
        AddLabels();
        if (_session.IsDragging)
            AddLabel(Shape.Drawn(_session.DragIndex), 0, -(Ghost.LabelRisePx + TipGapPx), LabelAlign.Above, LabelLook.Measure,
                _delta.Of(0, ShownDistance.Of(_session.DragDeltaMeters, Units)));
    }

    /// <summary>Writes the batches when something they show changed.</summary>
    public void Draw()
    {
        if (Host.Atlas.Version != _atlasVersion || _glyphs.MetricsVersion != _metricsVersion)
        {
            _atlasVersion = Host.Atlas.Version;
            _metricsVersion = _glyphs.MetricsVersion;
            _redrawMarks = true;
        }
        if (_redrawLines) DrawLines();
        if (_redrawMarks) DrawMarks();
        _redrawLines = _redrawMarks = false;
    }

    /// <summary>A text changed, not the geometry (the bearings' reference).</summary>
    protected void TextsChanged()
    {
        if (Shape.Count > 0) _changed = true;
    }

    protected void AddLabel(WorldPoint at, float x, float y, LabelAlign align, LabelLook look, string text) =>
        _labels.Add(new LabelCandidate(_labels.Count, at, x, y, align, LabelPriority.OwnShip, look, text, 0) { AnchorIsPlaced = true });

    private int MarkOrder => 2 * _order + 1;

    private void DrawLines()
    {
        DrawBelow(_center);
        _lineRecords.Clear(_center);
        _guideRecords.Clear(_center);
        if (Shape.Count > 0)
        {
            DrawLine(_lineRecords);
            if (_session.IsDragging) DrawDrag();
        }
        _lineRecords.Commit(Host.Scene, LineBatch, LineOrder + _order);
        _guideRecords.Commit(Host.Scene, GuideBatch, 2 * _order);
    }

    private void DrawMarks()
    {
        _markRecords.Clear(_center);
        if (Shape.Count > 0)
        {
            if (_session.IsDragging && Ghost.Fill is { } fill) _markRecords.Sprite(DragStart(), fill.Rect);
            DrawHandles();
        }
        _markRecords.Commit(Host.Scene, MarkBatch, MarkOrder);
    }

    private void DrawHandles()
    {
        var labels = CollectionsMarshal.AsSpan(_labels);
        // Each number right on its handle, so a handle over another hides
        // the other's.
        for (int k = 0; k < _shown.Count; k++)
        {
            DrawHandle(_markRecords, _shown[k], Shape.Drawn(_shown[k]));
            if (_numbered) DrawLabel(labels[k]);
        }
        foreach (ref readonly var label in labels[(_numbered ? _shown.Count : 0)..]) DrawLabel(label);
    }

    // A text the atlas has no room for comes with its next MetricsVersion.
    private void DrawLabel(in LabelCandidate label)
    {
        if (_glyphs.TryGetRect(label.Text, label.Look, out var rect)) _markRecords.Label(label, rect);
    }

    // Where the dragged vertex started, in the world copy it is drawn in.
    private WorldPoint DragStart() =>
        WorldWrap.Near(Projection.ToWorld(_session.DragOriginLat, _session.DragOriginLon), Shape.Drawn(_session.DragIndex).X);

    // The ghost's dashed ring, and the line to where the vertex is now.
    private void DrawDrag()
    {
        var ghost = Ghost;
        var start = DragStart();
        _guideRecords.Line(start, Shape.Drawn(_session.DragIndex), 0, EditLook.DeltaWidthPx, EditLook.DeltaDashPx, EditLook.DeltaGapPx,
            ghost.Line.WithOpacity(EditLook.DeltaOpacity));

        // CSS dashes: twice the stroke long, round ends included, and as far
        // apart.
        const float stroke = EditLook.GhostStrokePx;
        double radius = (ghost.SizePx - stroke) / 2;
        int dashes = (int)Math.Round(Math.PI * radius / (2 * stroke));
        double half = stroke / (2 * radius);
        for (int k = 0; k < dashes; k++)
        {
            double at = 2 * Math.PI * k / dashes;
            _guideRecords.Line(On(at - half), On(at + half), 0, stroke, 0, 0, ghost.Ring);
        }

        WorldPoint On(double angle) =>
            new(start.X + Math.Cos(angle) * radius / _scale, start.Y + Math.Sin(angle) * radius / _scale);
    }

    // --- Region -----------------------------------------------------------------------------

    protected bool InRegion(WorldPoint p) =>
        Math.Abs(p.X - _center.X) <= _regionHalf && Math.Abs(p.Y - _center.Y) <= _regionHalf;

    // A new one when the view, with half its diagonal around it, leaves the
    // region or has become small in it.
    private bool MoveRegion(MapCamera camera)
    {
        double w = camera.ViewportWidth, h = camera.ViewportHeight;
        double diagonal = Math.Sqrt(w * w + h * h) / camera.Scale;
        double away = Math.Max(Math.Abs(camera.Center.X - _center.X), Math.Abs(camera.Center.Y - _center.Y));
        if (away + diagonal <= _regionHalf && diagonal * RegionViews * RegionMaxZoomIn >= _regionHalf) return false;
        _center = camera.Center;
        _regionHalf = diagonal * RegionViews;
        return true;
    }

    // --- Touch ------------------------------------------------------------------------------

    /// <summary>Offers the handles, the later over the earlier.</summary>
    public void Test(HitTester tester)
    {
        Place();
        if (!Shape.MayHit(tester, HandlePx / 2)) return;
        double reach = tester.ReachPx(HandlePx / 2) / tester.Camera.Scale;
        double x = tester.World.X - Shape.Shift, y = tester.World.Y;
        var world = Shape.World;
        for (int i = 0; i < world.Length; i++)
        {
            if (Math.Abs(world[i].X - x) > reach || Math.Abs(world[i].Y - y) > reach) continue;
            tester.TestPlacedPolyline(new HitTarget(_slot, MarkOrder, MarkBatch, i), world.Slice(i, 1), Shape.Shift, HandlePx, HandlePx);
        }
    }

    /// <summary>Whether a hit is one of the handles; its key is the
    /// vertex.</summary>
    public bool IsHandle(in HitResult hit) => hit.IsHit && hit.Target.Batch == MarkBatch;

    /// <summary>Whether the tester's point is on the line, whatever else is
    /// there.</summary>
    public bool IsOnLine(HitTester tester)
    {
        Place();
        return LineTargetPx > 0 && Shape.Count > 1 && Shape.MayHit(tester, LineTargetPx / 2)
            && tester.TestPlacedPolyline(new HitTarget(SceneSlot.CpaOverlays, LineOrder + _order, LineBatch, 0), Shape.World,
                Shape.Shift, LineTargetPx, 0);
    }

    /// <summary>Where a vertex is drawn.</summary>
    public WorldPoint Drawn(int index)
    {
        Place();
        return Shape.Drawn(index);
    }

    public virtual void Dispose()
    {
        _glyphs.RemoveSource(this);
        Colors.Dispose();
        Host.Scene.Destroy(LineBatch);
        Host.Scene.Destroy(GuideBatch);
        Host.Scene.Destroy(MarkBatch);
    }
}
