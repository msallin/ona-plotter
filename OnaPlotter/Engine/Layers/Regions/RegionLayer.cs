using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Regions;

/// <summary>
/// The saved regions on the chart: every ring a translucent fill and its edge
/// in <see cref="SceneSlot.Regions"/>, under the tracks and every icon, a
/// hazard in red with a warning glyph at its focus.
///
/// <para><b>What is drawn.</b> A ring is read by <see cref="RegionRings"/>
/// and filled by <see cref="PolygonFill"/>, exactly where a tap on it lands
/// (<see cref="HitTester.TestPolygon"/>, both even-odd). A ring too tangled
/// to fill keeps its edge, which then takes the taps. A region none of whose
/// rings can be read is not drawn; both are logged. A ring is cut into its
/// triangles once, when it first comes near the view; so many that this
/// would hold the chart up (<see cref="MaxFrameWork"/>) come over several
/// frames.</para>
///
/// <para><b>Re-pushes.</b> <see cref="Add"/> of a region that shows is a
/// no-op. <see cref="Remove"/> and <see cref="Clear"/> only
/// unlist: the batches go in the next frame, so the page's redraw (remove,
/// then add) of an unchanged region changes nothing, uploads nothing and
/// allocates nothing, and a popup open on it stays; new text or a new kind
/// is taken in place. A changed shape is a new region.</para>
///
/// <para><b>World copies.</b> Each ring is drawn, and hit, in the copy the
/// camera shows of the middle of its box (<see cref="WorldWrap.NearView"/>):
/// by its first point, a ring wider than the chart would leave the chart
/// while the camera is over its far end. A ring wider than half the world
/// can still leave part of the view to its next copy, so it is drawn in
/// every copy the view reaches; where the copies of one wider than the world
/// overlap, its fill is darker. It is written relative to an origin near the
/// camera (<see cref="CameraOrigin"/>); a pan that moves none of these
/// writes nothing.</para>
///
/// <para><b>Off the view.</b> Every ring is two draws, so one well off the
/// view (<see cref="ViewPad"/>) is taken out of the scene and written again
/// when the camera comes back to it.</para>
///
/// <para>Nothing is allocated per frame. Not thread safe: the frame loop
/// and the page share the one WASM thread.</para>
/// </summary>
internal sealed class RegionLayer : IFrameStage, IHitSource, IDisposable
{
    /// <summary>Draw order of the hazard glyphs in
    /// <see cref="SceneSlot.Icons"/>: over the marks and the AIS targets,
    /// under the own boat and an MOB.</summary>
    public const int GlyphOrder = 200;

    public const string ColorToken = "var(--ann-region, #d4a850)";
    // The fill's own colour: a light chart darkens the edge only, so the fill
    // stays a tint and the depths under it keep their shades.
    internal const string TintToken = "var(--ann-region-tint, #d4a850)";
    public const float WidthPx = 1.8f;
    public const float HazardWidthPx = 2.4f;
    public const double EdgeOpacity = 0.92;
    public const double FillOpacity = 0.18;

    // The hazard's fill and glyph red is the same in every theme; its edge,
    // which must stand out from the chart, is the theme's danger ink.
    internal const string HazardEdgeToken = "var(--sev-danger, #dc2626)";
    public static readonly Rgba HazardColor = new(0xdc, 0x26, 0x26, 255);
    public const double HazardFillOpacity = 0.20;

    /// <summary>How far from the camera's centre a ring is still drawn, in
    /// half diagonals of the viewport: 1 is what it can show at any bearing,
    /// the rest keeps a small pan from writing rings.</summary>
    public const double ViewPad = 1.5;

    /// <summary>The work of cutting rings (<see cref="PolygonFill.Work"/>)
    /// after which a frame leaves the rest to the next: a few milliseconds.
    /// A ring that takes more is cut over several frames.</summary>
    public const int MaxFrameWork = 1_000_000;

    /// <summary>The warning glyph of a hazard region.</summary>
    public static readonly SpriteSpec HazardGlyph =
        new(SpriteShape.RegionHazard, 24, 0, Rgba.Transparent, Rgba.Transparent);

    private readonly GlEngineHost _host;
    private readonly ILogger _logger;
    private readonly Action<string> _notify;
    private readonly ThemeColors _colors;
    private readonly CameraOrigin _origin = new();
    private readonly RegionRings _rings = new();
    private readonly BatchHandle _glyphs;
    private readonly int _glyphSprite;

    private readonly List<Region> _regions = [];
    private readonly Dictionary<string, Region> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<long, Region> _byKey = [];
    // The regions reported as not drawn, or not filled, as they are: the
    // page's redraws add them again and again.
    private readonly Dictionary<string, LogGate> _flawed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LogGate> _tangled = new(StringComparer.Ordinal);
    // The hazards the helm was told are not filled. Not by the log's gate: a
    // region may be logged first and marked a hazard later.
    private readonly HashSet<string> _told = new(StringComparer.Ordinal);
    private long _lastKey;

    private float[] _records = [];
    // While a ring is cut over several frames: the ring, and what cuts it.
    private Ring? _cutting;
    private PolygonFill? _fill;
    // A region was unlisted: its batches go in the next frame unless it is
    // added again.
    private bool _purgeDue;
    private bool _dirty;
    private bool _glyphsDirty;
    private long _cameraVersion = -1;
    private long _atlasVersion = -1;
    private bool _disposed;

    /// <param name="host">The chart's engine.</param>
    /// <param name="logger">Where a region that cannot be drawn is reported.</param>
    /// <param name="notify">Tells the helm that a hazard is not filled.</param>
    public RegionLayer(GlEngineHost host, ILogger logger, Action<string> notify)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _notify = notify ?? throw new ArgumentNullException(nameof(notify));
        _colors = new ThemeColors(host, OnColors, ColorToken, HazardEdgeToken, TintToken);
        _glyphs = host.Scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
        // Up front, so the first hazard has its glyph in its first frame.
        _glyphSprite = host.Atlas.Sprite(HazardGlyph);
        host.AddStage(FramePhase.Layers, this);
        host.AddHitSource(this);
    }

    /// <summary>The hazard glyphs' batch (tests).</summary>
    internal BatchHandle Glyphs => _glyphs;

    /// <summary>The fill and edge batches of ring <paramref name="ring"/> of
    /// the region drawn as <paramref name="id"/> (tests).</summary>
    internal (BatchHandle Fill, BatchHandle Edge) Batches(string id, int ring = 0)
    {
        var r = _byId[id].Rings[ring];
        return (r.Fill, r.Edge);
    }

    /// <summary>Regions shown.</summary>
    public int Count
    {
        get
        {
            int n = 0;
            foreach (var region in _regions) if (region.Listed) n++;
            return n;
        }
    }

    /// <summary>Shows a region (see
    /// <see cref="Facades.INotesRegionsLayer.AddRegion"/>); ignored
    /// while its id shows already.</summary>
    public void Add(RegionSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        string id = spec.Id;
        if (_disposed || _byId.TryGetValue(id, out var region) && region.Listed) return;
        _rings.Read(spec.Rings);
        Report(id, spec.Rings.Count);
        if (region is not null && !region.HasShape(_rings))
        {
            Forget(region);
            _regions.Remove(region);
            region = null;
        }
        if (region is null)
        {
            if (_rings.Count == 0) return;
            region = Create(id);
        }
        region.Listed = true;
        Describe(region, spec);
        _host.RequestFrame();
    }

    /// <summary>Takes a region off the chart in the next frame.</summary>
    public void Remove(string id)
    {
        if (_disposed || !_byId.TryGetValue(id, out var region)) return;
        Unlist(region);
    }

    /// <summary>Takes every region off the chart in the next frame.</summary>
    public void Clear()
    {
        if (_disposed) return;
        foreach (var region in _regions) Unlist(region);
    }

    // Logs once what of a region is not drawn, until it is read whole. The
    // helm hears of it where the region is read from the server
    // (RegionFlawNotices).
    private void Report(string id, int given)
    {
        if (_rings.Count > 0 && _rings.Dropped == 0) _flawed.Recover(id);
        else if (!_flawed.ShouldLog(id)) return;
        else if (given == 0) _logger.LogWarning("[map] region {Id} has no outline and is not drawn", id);
        else
        {
            _logger.LogWarning("[map] region {Id}: {Dropped} of {Count} rings have no usable outline and are not drawn",
                id, _rings.Dropped, given);
        }
    }

    private void Unlist(Region region)
    {
        if (!region.Listed) return;
        region.Listed = false;
        _purgeDue = true;
        _host.RequestFrame();
    }

    /// <summary>The key of the region shown as <paramref name="id"/>, the
    /// box round its first ring (its corners in world units) and its focus;
    /// false for one not shown.</summary>
    public bool TryGetFocus(string id, out long key, out WorldPoint min, out WorldPoint max, out WorldPoint focus)
    {
        key = 0;
        min = max = focus = default;
        if (_disposed || !_byId.TryGetValue(id, out var region) || !region.Listed) return false;
        key = region.Key;
        (min, max) = (region.Rings[0].Min, region.Rings[0].Max);
        focus = region.Focus;
        return true;
    }

    /// <summary>The key of the region a hit landed on; false for a miss, a
    /// hit on anything else, or a region that has left.</summary>
    public bool TryResolveHit(in HitResult hit, out long key)
    {
        key = hit.Target.Key;
        if (!hit.IsHit || !_byKey.TryGetValue(key, out var region) || !region.Listed) return false;
        foreach (var ring in region.Rings) if (hit.Target.Batch == ring.Fill) return true;
        return false;
    }

    /// <summary>The popup of the region under <paramref name="key"/> now, the
    /// same object until it changes; false once it left. Allocates
    /// nothing.</summary>
    public bool TryGetShown(long key, out RegionPopup popup)
    {
        bool shown = _byKey.TryGetValue(key, out var region) && region.Listed;
        popup = shown ? region!.Popup : null!;
        return shown;
    }

    /// <summary>Where a point of the region under <paramref name="key"/>, in
    /// any world copy, is drawn now: in the copy of the ring it is in, or for
    /// one in several copies in the one on screen.</summary>
    public WorldPoint Drawn(long key, WorldPoint point)
    {
        if (!_byKey.TryGetValue(key, out var region)) return point;
        Ring? nearest = null;
        WorldPoint inRing = default;
        double least = double.PositiveInfinity;
        foreach (var ring in region.Rings)
        {
            // A tap on an edge may be just outside its box.
            var p = WorldWrap.Near(point, ring.Middle.X);
            double off = Math.Max(Math.Max(ring.Min.X - p.X, p.X - ring.Max.X), Math.Max(ring.Min.Y - p.Y, p.Y - ring.Max.Y));
            if (off >= least) continue;
            (nearest, inRing, least) = (ring, p, off);
        }
        return nearest!.IsWide ? WorldWrap.NearView(point, _host.Camera) : new WorldPoint(inRing.X + nearest.Shift, inRing.Y);
    }

    // --- Regions ----------------------------------------------------------------------------

    // A region of the shape just read.
    private Region Create(string id)
    {
        var rings = new Ring[_rings.Count];
        for (int i = 0; i < rings.Length; i++)
        {
            var points = _rings[i].ToArray();
            var (min, max) = Polylines.Bounds(points);
            // The fill first, so an edge is over its own fill and under the
            // next ring's.
            rings[i] = new Ring(points, min, max,
                _host.Scene.Create(SceneSlot.Regions, BatchKind.Triangles),
                _host.Scene.Create(SceneSlot.Regions, BatchKind.Lines));
        }
        var region = new Region(++_lastKey, id, rings);
        _regions.Add(region);
        _byId.Add(id, region);
        _byKey.Add(region.Key, region);
        return region;
    }

    // Takes a region's text and kind, making its popup anew only when a
    // field changed.
    private void Describe(Region region, RegionSpec spec)
    {
        var (_, _, areaSqM, title, description, isHazard, centerLat, centerLon, radiusMeters, createdAtIso) = spec;
        bool circle = centerLat is double a && centerLon is double b && double.IsFinite(a) && double.IsFinite(b);
        if (!circle) centerLat = centerLon = radiusMeters = null;
        var was = region.Popup;
        int corners = PolygonGeometry.OpenLength(_rings.First);
        if (was is not null && was.IsHazard == isHazard && Nullable.Equals(was.AreaSqM, areaSqM)
            && Nullable.Equals(was.CenterLat, centerLat) && Nullable.Equals(was.CenterLon, centerLon)
            && Nullable.Equals(was.RadiusMeters, radiusMeters) && was.VertexCount == corners
            && string.Equals(was.Title, title, StringComparison.Ordinal)
            && string.Equals(was.Description, description, StringComparison.Ordinal)
            && string.Equals(was.CreatedAtIso, createdAtIso, StringComparison.Ordinal)) return;
        var first = region.Rings[0];
        var (lat, lon) = circle ? (centerLat!.Value, centerLon!.Value) : RegionCentroid.Of(_rings.First);
        region.Focus = WorldWrap.Near(Projection.ToWorld(lat, lon), first.Middle.X);
        // Its copy on screen is read in the next frame.
        _cameraVersion = -1;
        if (!circle) lon = Projection.NormalizeLongitude(lon);
        region.Popup = new RegionPopup(region.Id, title, description, isHazard, areaSqM, centerLat, centerLon,
            radiusMeters, lat, lon, corners, createdAtIso);
        if (was is null || was.IsHazard != isHazard)
        {
            MarkDirty(region);
            // Its rings may be cut already.
            ReportTangled(region);
        }
        _glyphsDirty = true;
    }

    private void MarkDirty(Region region)
    {
        foreach (var ring in region.Rings) ring.IsDirty = true;
        _dirty = true;
    }

    private void OnColors()
    {
        foreach (var region in _regions) MarkDirty(region);
    }

    private void Forget(Region region)
    {
        foreach (var ring in region.Rings)
        {
            _host.Scene.Destroy(ring.Fill);
            _host.Scene.Destroy(ring.Edge);
        }
        // A region added since under its id stays.
        if (_byId.TryGetValue(region.Id, out var held) && held == region) _byId.Remove(region.Id);
        _byKey.Remove(region.Key);
        _glyphsDirty = true;
    }

    private void Purge()
    {
        foreach (var region in _regions) if (!region.Listed) Forget(region);
        _regions.RemoveAll(static region => !region.Listed);
        _purgeDue = false;
    }

    // --- Frame ------------------------------------------------------------------------------

    // The Layers phase. What is due is marked done after it was done: a frame
    // that fails is run again.
    void IFrameStage.Run(double t)
    {
        if (_purgeDue) Purge();
        var camera = _host.Camera;
        if (_regions.Count > 0 && camera.Version != _cameraVersion)
        {
            Follow(camera);
            _cameraVersion = camera.Version;
        }
        if (_dirty)
        {
            _dirty = !WriteRings();
            if (_dirty) _host.RequestFrame();
        }
        if (_glyphsDirty || _host.Atlas.Version != _atlasVersion)
        {
            WriteGlyphs();
            _glyphsDirty = false;
            _atlasVersion = _host.Atlas.Version;
        }
    }

    // Each ring's world copies, and whether it is near the view.
    private void Follow(MapCamera camera)
    {
        bool moved = _origin.Update(camera);
        double reach = ViewPad * double.Hypot(camera.ViewportWidth, camera.ViewportHeight) / 2 / camera.Scale;
        double x = camera.Center.X, y = camera.Center.Y;
        foreach (var region in _regions)
        {
            foreach (var ring in region.Rings)
            {
                double shift;
                int copies = 1;
                if (ring.IsWide)
                {
                    // Every copy the view reaches, from the westernmost.
                    shift = Math.Ceiling(x - reach - ring.Max.X);
                    copies = (int)(Math.Floor(x + reach - ring.Min.X) - shift) + 1;
                }
                else shift = WorldWrap.NearView(ring.Middle, camera).X - ring.Middle.X;
                bool rewrite = moved || shift != ring.Shift || copies != ring.Copies;
                (ring.Shift, ring.Copies) = (shift, copies);
                bool wasNear = ring.IsNear;
                ring.IsNear = ring.Min.X + shift <= x + reach && ring.Max.X + shift >= x - reach
                    && ring.Min.Y <= y + reach && ring.Max.Y >= y - reach;
                if (rewrite || ring.IsNear && !wasNear) ring.IsDirty = _dirty = true;
                if (ring.IsNear || !wasNear) continue;
                _host.Scene.Remove(ring.Fill);
                _host.Scene.Remove(ring.Edge);
                ring.IsDrawn = false;
            }
            // The focus is in its first ring's copy; of several, in the one
            // on screen.
            var first = region.Rings[0];
            double focus = first.IsWide ? WorldWrap.NearView(region.Focus, camera).X - region.Focus.X : first.Shift;
            if (!moved && focus == region.FocusShift) continue;
            region.FocusShift = focus;
            _glyphsDirty = true;
        }
    }

    // The rings that changed and are near the view, one not drawn before cut
    // into its triangles first; false when some are left for the next frame.
    private bool WriteRings()
    {
        long work = _fill?.Work ?? 0;
        bool all = true;
        foreach (var region in _regions)
        {
            foreach (var ring in region.Rings)
            {
                if (!ring.IsDirty || !ring.IsNear) continue;
                if (ring.Triangles is null)
                {
                    if (!Cut(ring, MaxFrameWork - (int)Math.Min(MaxFrameWork, (_fill?.Work ?? 0) - work)))
                    {
                        all = false;
                        continue;
                    }
                    ReportTangled(region);
                }
                Write(ring, region.IsHazard);
                ring.IsDirty = false;
            }
        }
        // Its buffers are of the largest ring's size, and a ring is cut once.
        if (all) (_fill, _cutting) = (null, null);
        return all;
    }

    // Cuts a ring, going on where the frame before left it; false when the
    // work left in this frame is used up first.
    private bool Cut(Ring ring, int work)
    {
        if (work == 0) return false;
        _fill ??= new PolygonFill();
        // Taken again only once this part went well: one that throws starts
        // over.
        bool started = _cutting == ring;
        _cutting = null;
        if (!started) _fill.Start(ring.Corners, []);
        if (_fill.Continue(ring.Corners, [], work))
        {
            ring.Take(_fill);
            return true;
        }
        _cutting = ring;
        return false;
    }

    // Says once that a region has a ring too tangled to fill, until every
    // ring of the id is filled; of a hazard to the helm too.
    private void ReportTangled(Region region)
    {
        bool whole = true;
        foreach (var ring in region.Rings)
        {
            whole &= ring.Triangles is not null;
            if (!ring.IsTangled) continue;
            if (!region.IsHazard) _told.Remove(region.Id);
            else if (_told.Add(region.Id))
            {
                string called = string.IsNullOrEmpty(region.Popup.Title) ? region.Id : region.Popup.Title;
                _notify($"The hazard area {called} is not filled: its outline crosses itself too often");
            }
            if (_tangled.ShouldLog(region.Id))
                _logger.LogWarning("[map] region {Id} has a ring too tangled to fill; only its edge is drawn", region.Id);
            return;
        }
        if (!whole) return;
        _told.Remove(region.Id);
        _tangled.Recover(region.Id);
    }

    private void Write(Ring ring, bool hazard)
    {
        var origin = _origin.Value;
        var color = hazard ? HazardColor : _colors[0];
        var edgeColor = hazard ? _colors[1] : color;
        if (ring.IsFilled)
        {
            var fill = hazard ? HazardColor.WithOpacity(HazardFillOpacity) : _colors[2].WithOpacity(FillOpacity);
            var corners = ring.Triangles!;
            double x = ring.Middle.X + ring.Shift - origin.X, y = ring.Middle.Y - origin.Y;
            var records = Records(ring.Copies * corners.Length / 2 * TriangleVertex.Floats);
            int at = 0;
            for (int copy = 0; copy < ring.Copies; copy++)
            {
                for (int i = 0; i < corners.Length; i += 2, at += TriangleVertex.Floats)
                    TriangleVertex.Write(records[at..], (float)(x + copy + corners[i]), (float)(y + corners[i + 1]), fill);
            }
            _host.Scene.Set(ring.Fill, origin, records);
        }
        int length = (ring.Points.Length - 1) * LineRecord.Floats;
        var edge = Records(ring.Copies * length);
        for (int copy = 0; copy < ring.Copies; copy++)
        {
            // The points stay in their own copy: the origin moves instead.
            Polylines.WriteRecords(ring.Points, new WorldPoint(origin.X - ring.Shift - copy, origin.Y),
                hazard ? HazardWidthPx : WidthPx, 0, 0, edgeColor.WithOpacity(EdgeOpacity), edge[(copy * length)..]);
        }
        _host.Scene.Set(ring.Edge, origin, edge);
        ring.IsDrawn = true;
    }

    // One glyph per hazard region, at its focus.
    private void WriteGlyphs()
    {
        var rect = _host.Atlas.SpriteRect(_glyphSprite);
        var origin = _origin.Value;
        int hazards = 0;
        if (!rect.IsEmpty)
        {
            foreach (var region in _regions) if (region.IsHazard) hazards++;
        }
        if (hazards == 0)
        {
            _host.Scene.Remove(_glyphs);
            return;
        }
        var records = Records(hazards * QuadRecord.Floats);
        int n = 0;
        foreach (var region in _regions)
        {
            if (!region.IsHazard) continue;
            QuadRecord.WriteSprite(records[(n++ * QuadRecord.Floats)..],
                (float)(region.Focus.X + region.FocusShift - origin.X), (float)(region.Focus.Y - origin.Y),
                rect, 0, 0, 0, northUp: false, Rgba.White);
        }
        _host.Scene.Set(_glyphs, origin, records, GlyphOrder);
    }

    private Span<float> Records(int floats)
    {
        Buffers.EnsureCapacityDiscarding(ref _records, floats);
        return _records.AsSpan(0, floats);
    }

    // --- Hits -------------------------------------------------------------------------------

    // Each ring as it is drawn, rejected by its box first. Both kinds of hit
    // are the ring's fill batch's: one region, one place in the stack.
    void IHitSource.Test(HitTester tester)
    {
        var touch = tester.World;
        foreach (var region in _regions)
        {
            if (!region.Listed) continue;
            float width = region.IsHazard ? HazardWidthPx : WidthPx;
            foreach (var ring in region.Rings)
            {
                if (!ring.IsDrawn) continue;
                bool filled = ring.IsFilled;
                double reach = filled ? 0 : tester.ReachPx(width / 2.0) / tester.Camera.Scale;
                if (touch.Y < ring.Min.Y - reach || touch.Y > ring.Max.Y + reach) continue;
                var target = new HitTarget(SceneSlot.Regions, 0, ring.Fill, region.Key);
                for (int copy = 0; copy < ring.Copies; copy++)
                {
                    double shift = ring.Shift + copy, x = touch.X - shift;
                    if (x < ring.Min.X - reach || x > ring.Max.X + reach) continue;
                    if (filled) tester.TestPolygon(target, ring.Corners, shift);
                    else tester.TestPlacedPolyline(target, ring.Points, shift, width, width);
                }
            }
        }
    }

    /// <summary>Takes the regions off the engine. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.RemoveStage(FramePhase.Layers, this);
        _host.RemoveHitSource(this);
        _colors.Dispose();
        foreach (var region in _regions) Forget(region);
        _regions.Clear();
        _host.Scene.Destroy(_glyphs);
        _host.RequestFrame();
    }

    private sealed class Region(long key, string id, Ring[] rings)
    {
        public readonly long Key = key;
        public readonly string Id = id;
        public readonly Ring[] Rings = rings;
        public RegionPopup Popup = null!;
        // The circle's centre or the first ring's centroid, in that ring's
        // world copy; FocusShift is to the copy drawn.
        public WorldPoint Focus;
        public double FocusShift;
        public bool Listed;

        public bool IsHazard => Popup.IsHazard;

        public bool HasShape(RegionRings read)
        {
            if (read.Count != Rings.Length) return false;
            for (int i = 0; i < Rings.Length; i++)
            {
                if (!read[i].SequenceEqual(Rings[i].Points)) return false;
            }
            return true;
        }
    }

    // One ring: its points (the first repeated at the end), the triangles
    // that fill it and its box, all in the world copy it was read in; Shift
    // is to the copy drawn, or the first of its Copies.
    private sealed class Ring
    {
        public Ring(WorldPoint[] points, WorldPoint min, WorldPoint max, BatchHandle fill, BatchHandle edge)
        {
            (Points, Min, Max, Fill, Edge) = (points, min, max, fill, edge);
            Middle = new WorldPoint((min.X + max.X) / 2, (min.Y + max.Y) / 2);
            IsWide = max.X - min.X > 0.5;
        }

        public void Take(PolygonFill fill)
        {
            IsTangled = fill.TooTangled;
            var triangles = fill.Triangles;
            Triangles = new float[2 * triangles.Length];
            for (int i = 0; i < triangles.Length; i++)
            {
                Triangles[2 * i] = (float)(triangles[i].X - Middle.X);
                Triangles[2 * i + 1] = (float)(triangles[i].Y - Middle.Y);
            }
        }

        public readonly WorldPoint[] Points;
        // X, Y pairs from Middle: as floats half the memory, and off by under
        // a metre in a ring of a hundred degrees. Null until cut, none when
        // the ring has no area or is too tangled.
        public float[]? Triangles;
        public bool IsTangled;
        public readonly WorldPoint Min;
        public readonly WorldPoint Max;
        public readonly WorldPoint Middle;
        public readonly BatchHandle Fill;
        public readonly BatchHandle Edge;
        // Wider than half the world: more than one copy may be drawn.
        public readonly bool IsWide;
        public double Shift;
        public int Copies = 1;
        public bool IsNear;
        // Its records are to be written once it is near.
        public bool IsDirty;
        public bool IsDrawn;

        public bool IsFilled => Triangles is { Length: > 0 };

        public ReadOnlySpan<WorldPoint> Corners => Points.AsSpan(0, Points.Length - 1);
    }
}
