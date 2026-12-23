using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Ais;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Marks;

/// <summary>
/// A set of fixed chart marks, each a sprite at a position with an optional
/// name, kept in step with the full snapshots a page pushes (the AtoNs, the
/// marine POIs, the notes): the GL side of <c>atonLayer.js</c> and
/// <c>marinePoiLayer.js</c>, which <see cref="AtonLayer"/> and
/// <see cref="MarinePoiLayer"/> read their payloads into.
///
/// <para><b>Snapshots.</b> <see cref="Replace"/> diffs by id, as the Leaflet
/// layers do: a new id is added, a known one takes the entry (its position,
/// sprite and name each change only when they differ), and an id missing
/// from the snapshot leaves. A snapshot equal to what is drawn, the same
/// array again or a new one (a reset's re-push), changes nothing and
/// allocates nothing, duplicate ids included. Entries the reader refuses
/// (no id, no finite position) are skipped. A later entry with an id
/// already in the snapshot wins, as on Leaflet, and takes the mark's place
/// in the order of a new snapshot's marks. The marks keep the order
/// they arrived in (a removal closes the gap in place), newer ones drawn
/// over older ones, which is also the order a tie between two hits is
/// broken in (the later key).</para>
///
/// <para><b>Drawing.</b> One quad batch in <see cref="SceneSlot.Icons"/> at
/// the set's order, written relative to an origin near the camera
/// (<see cref="CameraOrigin"/>), each mark in the world copy the camera
/// shows (<see cref="WorldWrap.NearView"/>), upright on screen (the Leaflet
/// marks turn with the chart; their letters are meant to be read). It is
/// rewritten when the marks, the origin, a mark's world copy or the sprite
/// atlas changed. The sprites the layer names are added up front, so the
/// first snapshot is drawn in the frame it arrives.</para>
///
/// <para><b>Visibility</b> hides the marks, their labels and their hits and
/// keeps the set, so showing it again needs no new snapshot.</para>
///
/// <para><b>Labels</b> (an <see cref="ILabelSource"/> with no Danger
/// prefix). From <see cref="MinLabelZoom"/> (where vessel names start, read
/// while no gesture runs, as Leaflet re-labels on <c>zoomend</c>) and while
/// <see cref="SetNamesShown"/> allows (the chart's name switch: the AIS
/// labels toggle and harbour mode), each named mark offers its name right
/// of its symbol at the set's name priority, the marks that warn of a
/// danger (<see cref="MarkLook.Danger"/>) first, and the placer drops what
/// collides. A name is never a Danger label: a buoy is not an alarm, and
/// reserving its symbol in the Danger stage would push the CPA and MOB
/// labels aside. Marks whose symbol is kept from the lower labels
/// (<see cref="LabelPriorities.KeepsSymbolFromLower"/>) are offered without a
/// name too, symbol only. The Leaflet chart labels neither layer: its names are in
/// the popups. A set made without a name priority has no names at
/// all.</para>
///
/// <para><b>Hits</b>: a mark is its sprite box (<see cref="MarkLook.SizePx"/>,
/// lifted by <see cref="MarkLook.LiftPx"/>), where and once it was drawn;
/// <see cref="TryResolve"/> names the entry a hit landed on, never one that
/// left.</para>
///
/// <para>Per frame and per snapshot of known marks nothing is allocated. Not
/// thread safe: the frame loop and the page share the one WASM thread.</para>
/// </summary>
internal sealed class MarkSet<T> : IFrameStage, IHitSource, ILabelSource, IDisposable where T : class
{
    /// <summary>Lowest zoom with names: the AIS names' (<c>AIS_LABEL_MIN_ZOOM</c>).</summary>
    public const double MinLabelZoom = AisLabelCandidates.MinLabelZoom;

    /// <summary>Clear CSS px between a symbol's box and its name: the AIS
    /// names' gap.</summary>
    public const float NameGapPx = AisLabelCandidates.NameGapPx;

    // The reach box's side over its half width: its diagonal covers the
    // upright sprite on a turned chart.
    private static readonly double Diagonal = Math.Sqrt(2);

    private readonly GlEngineHost _host;
    private readonly IMarkReader<T> _reader;
    private readonly int _order;
    private readonly LabelPriority? _namePriority;
    private readonly BatchHandle _batch;
    private readonly PlacedLabelBatch? _labels;
    private readonly LabelsStage? _labelsStage;
    private readonly CameraOrigin _origin = new();

    private readonly List<Mark> _marks = [];
    private readonly Dictionary<string, Mark> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<long, Mark> _byKey = [];
    private long _lastKey;
    private int _stamp;

    private LabelCandidate[] _candidates = [];
    private int _candidateCount;
    private long _labelVersion;

    private float[] _records = [];
    private bool _visible;
    private bool _namesAtZoom;
    private bool _namesShown = true;
    private bool _geometryDirty = true;
    private bool _labelsDirty = true;
    private long _cameraVersion = -1;
    private long _atlasVersion = -1;
    private bool _disposed;

    /// <param name="host">The chart's engine, which places labels.</param>
    /// <param name="glyphs">The label atlas attached to it.</param>
    /// <param name="reader">Reads a payload entry as a mark.</param>
    /// <param name="sprites">Every sprite a mark may take, added up front.</param>
    /// <param name="order">Draw order of the marks in <see cref="SceneSlot.Icons"/>
    /// and of their names in <see cref="SceneSlot.Labels"/>.</param>
    /// <param name="namePriority">The names' priority; null for marks without
    /// names.</param>
    /// <param name="visible">Whether the set starts shown.</param>
    public MarkSet(GlEngineHost host, GlyphAtlas glyphs, IMarkReader<T> reader, ReadOnlySpan<SpriteSpec> sprites,
        int order, LabelPriority? namePriority, bool visible)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        ArgumentNullException.ThrowIfNull(glyphs);
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _order = order;
        _namePriority = namePriority;
        _visible = visible;
        foreach (ref readonly var sprite in sprites) host.Atlas.Sprite(sprite);
        _batch = host.Scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
        host.AddStage(FramePhase.Layers, this);
        host.AddHitSource(this);
        if (namePriority is null) return;
        // Names are never moved off their place (only the Danger stage moves
        // labels, and these are lower labels): no leader is ever drawn.
        _labels = new PlacedLabelBatch(host, glyphs, this, order, 0, Rgba.Transparent);
        _labelsStage = new LabelsStage(this, _labels);
        host.AddLabelSource(this);
        host.AddStage(FramePhase.Labels, _labelsStage);
    }

    /// <summary>Marks held, shown or not.</summary>
    public int Count => _marks.Count;

    /// <summary>Whether the marks are shown.</summary>
    public bool Visible => _visible;

    /// <summary>The marks' batch (tests).</summary>
    internal BatchHandle Batch => _batch;

    /// <summary>The names' batches, null without names (tests).</summary>
    internal PlacedLabelBatch? Labels => _labels;

    /// <summary>The batches' origin (tests).</summary>
    internal WorldPoint Origin => _origin.Value;

    long ILabelSource.LabelVersion => _labelVersion;

    ReadOnlySpan<LabelCandidate> ILabelSource.LabelCandidates => _candidates.AsSpan(0, _candidateCount);

    int ILabelSource.DangerCount => 0;

    /// <summary>Takes the snapshot (see the remarks): adds, updates and
    /// removes by id, and asks for a frame when anything changed.</summary>
    public void Replace(ReadOnlySpan<T> items)
    {
        if (_disposed) return;
        int stamp = ++_stamp;
        int before = _marks.Count;
        // From the end, so the entry that wins a duplicate id is read first
        // and the earlier ones are skipped: an equal re-push changes nothing.
        for (int i = items.Length - 1; i >= 0; i--)
        {
            var item = items[i];
            if (item is null || !_reader.TryRead(item, out string id, out double lat, out double lon, out var look)) continue;
            if (!_byId.TryGetValue(id, out var mark))
            {
                mark = new Mark(id, ++_lastKey);
                _marks.Add(mark);
                _byId.Add(id, mark);
                _byKey.Add(mark.Key, mark);
            }
            else if (mark.Seen == stamp) continue;
            mark.Payload = item;
            mark.Seen = stamp;
            // A new mark's NaN position never equals.
            if (mark.Lat != lat || mark.Lon != lon)
            {
                mark.Lat = lat;
                mark.Lon = lon;
                var world = Projection.ToWorld(lat, lon);
                mark.World = new WorldPoint(Projection.WrapX(world.X), world.Y);
                _geometryDirty = _labelsDirty = true;
            }
            if (mark.Sprite is null || look != mark.Look)
            {
                var was = mark.Look;
                var sprite = look.Sprite;
                if (mark.Sprite is null || sprite != was.Sprite || look.LiftPx != was.LiftPx)
                {
                    mark.Sprite ??= new AtlasSprite(_host.Atlas);
                    mark.Sprite.Ask(sprite);
                    _geometryDirty = true;
                }
                if (!string.Equals(look.Label, was.Label, StringComparison.Ordinal) || look.Danger != was.Danger
                    || look.SizePx != was.SizePx) _labelsDirty = true;
                mark.Look = look;
            }
        }
        // The new marks were met last first: put them in snapshot order.
        if (_marks.Count - before > 1) _marks.Reverse(before, _marks.Count - before);
        // Close the gaps of the marks that left in place, keeping the order.
        int kept = 0;
        for (int i = 0; i < _marks.Count; i++)
        {
            var mark = _marks[i];
            if (mark.Seen != stamp)
            {
                _byId.Remove(mark.Id);
                _byKey.Remove(mark.Key);
                _geometryDirty = _labelsDirty = true;
                continue;
            }
            _marks[kept++] = mark;
        }
        if (kept < _marks.Count) _marks.RemoveRange(kept, _marks.Count - kept);
        if (_geometryDirty || _labelsDirty) _host.RequestFrame();
    }

    /// <summary>Whether the chart shows names at all (the AIS labels toggle
    /// on and harbour mode off); the zoom still gates them.</summary>
    public void SetNamesShown(bool shown)
    {
        if (_disposed || shown == _namesShown) return;
        _namesShown = shown;
        _labelsDirty = true;
        _host.RequestFrame();
    }

    /// <summary>Shows or hides the marks, their names and their hits,
    /// keeping the set.</summary>
    public void SetVisible(bool visible)
    {
        if (_disposed || visible == _visible) return;
        _visible = visible;
        _geometryDirty = _labelsDirty = true;
        // A hidden set does not follow the camera: the origin and the world
        // copies are read again before it is drawn.
        _cameraVersion = -1;
        _host.RequestFrame();
    }

    /// <summary>The entry a hit on this set landed on; false for a miss, a
    /// hit on anything else, or an entry that has left.</summary>
    public bool TryResolve(in HitResult hit, out T payload)
    {
        payload = null!;
        if (!hit.IsHit || hit.Target.Batch != _batch || !_byKey.TryGetValue(hit.Target.Key, out var mark)) return false;
        payload = mark.Payload;
        return true;
    }

    /// <summary>The entry drawn under <paramref name="key"/> (a hit's
    /// <see cref="HitTarget.Key"/>) now, and where; false once it left or
    /// while the set is hidden. Allocates nothing.</summary>
    public bool TryGetShown(long key, out T payload, out WorldPoint world)
    {
        payload = null!;
        world = default;
        if (_disposed || !_visible || !_byKey.TryGetValue(key, out var mark)) return false;
        payload = mark.Payload;
        world = mark.World;
        return true;
    }

    /// <summary>The key of the entry drawn as <paramref name="id"/>, for
    /// <see cref="TryGetShown"/>; false for one the set does not hold.</summary>
    public bool TryGetKey(string id, out long key)
    {
        bool found = _byId.TryGetValue(id, out var mark);
        key = found ? mark!.Key : 0;
        return found;
    }

    // The Layers phase.
    void IFrameStage.Run(double t)
    {
        var camera = _host.Camera;
        if (_visible && camera.Version != _cameraVersion)
        {
            _cameraVersion = camera.Version;
            if (_origin.Update(camera) || CopiesMoved(camera)) _geometryDirty = true;
        }
        if (_host.Gestures.IsIdle)
        {
            bool names = camera.Zoom >= MinLabelZoom;
            if (names != _namesAtZoom)
            {
                _namesAtZoom = names;
                _labelsDirty = true;
            }
        }
        // Marked done after it was done: a frame that fails is run again.
        if (_labelsDirty && _labels is not null) OfferLabels();
        _labelsDirty = false;
        if (_geometryDirty || _host.Atlas.Version != _atlasVersion)
        {
            Write(camera);
            _geometryDirty = false;
            _atlasVersion = _host.Atlas.Version;
        }
    }

    // Whether the camera shows a drawn mark in another world copy than the
    // one it was written in.
    private bool CopiesMoved(MapCamera camera)
    {
        for (int i = 0; i < _marks.Count; i++)
        {
            var mark = _marks[i];
            if (mark.IsDrawn && WorldWrap.NearView(mark.World, camera).X != mark.Drawn.X) return true;
        }
        return false;
    }

    private void Write(MapCamera camera)
    {
        if (!_visible)
        {
            // Hidden marks are not on screen: nothing to hit until written.
            for (int i = 0; i < _marks.Count; i++) _marks[i].IsDrawn = false;
            _host.Scene.Remove(_batch);
            return;
        }
        var origin = _origin.Value;
        int n = 0;
        for (int i = 0; i < _marks.Count; i++)
        {
            var mark = _marks[i];
            var rect = mark.Sprite!.Rect;
            mark.IsDrawn = !rect.IsEmpty;
            if (!mark.IsDrawn) continue;
            var drawn = mark.Drawn = WorldWrap.NearView(mark.World, camera);
            int need = (n + 1) * QuadRecord.Floats;
            if (_records.Length < need) Array.Resize(ref _records, Math.Max(need, 2 * _records.Length));
            QuadRecord.WriteSprite(_records.AsSpan(n * QuadRecord.Floats), (float)(drawn.X - origin.X),
                (float)(drawn.Y - origin.Y), rect, 0, -mark.Look.LiftPx, 0, northUp: false, Rgba.White);
            n++;
        }
        if (n == 0) _host.Scene.Remove(_batch);
        else _host.Scene.Set(_batch, origin, _records.AsSpan(0, n * QuadRecord.Floats), _order);
    }

    // The candidates: from MinLabelZoom while names are shown, the danger
    // marks' names, then the others'.
    private void OfferLabels()
    {
        int n = 0;
        if (_visible && _namesShown && _namesAtZoom)
        {
            if (_candidates.Length < _marks.Count) _candidates = new LabelCandidate[Math.Max(_marks.Count, 2 * _candidates.Length)];
            n = OfferNames(n, danger: true);
            n = OfferNames(n, danger: false);
        }
        // Drop the strings of candidates that left, so they can go.
        if (_candidateCount > n) Array.Clear(_candidates, n, _candidateCount - n);
        _candidateCount = n;
        _labelVersion++;
    }

    private int OfferNames(int n, bool danger)
    {
        var priority = _namePriority!.Value;
        bool keepsSymbol = priority.KeepsSymbolFromLower();
        for (int i = 0; i < _marks.Count; i++)
        {
            var mark = _marks[i];
            var look = mark.Look;
            if (look.Danger != danger) continue;
            if (look.Label.Length == 0)
            {
                if (keepsSymbol) _candidates[n++] = LabelCandidate.SymbolOnly(mark.Key, mark.World, priority, look.SizePx);
                continue;
            }
            _candidates[n++] = new LabelCandidate(mark.Key, mark.World, look.SizePx / 2 + NameGapPx, 0,
                LabelAlign.Right, priority, LabelLook.Name, look.Label, look.SizePx);
        }
        return n;
    }

    // Each drawn mark near the query, rejected by a box of the tester's
    // reach first; the diagonal covers the upright sprite on a turned chart.
    void IHitSource.Test(HitTester tester)
    {
        if (!_visible || _marks.Count == 0) return;
        var touch = tester.World;
        double scale = tester.Camera.Scale;
        for (int i = 0; i < _marks.Count; i++)
        {
            var mark = _marks[i];
            if (!mark.IsDrawn) continue;
            float size = mark.Look.SizePx, lift = mark.Look.LiftPx;
            double reach = tester.ReachPx(size / 2.0 + Math.Abs(lift)) * Diagonal / scale;
            var at = mark.Drawn;
            if (Math.Abs(Projection.UnwrapNear(at.X, touch.X) - touch.X) > reach || Math.Abs(at.Y - touch.Y) > reach) continue;
            tester.TestIcon(new HitTarget(SceneSlot.Icons, _order, _batch, mark.Key), at, new IconRect(0, -lift, size, size));
        }
    }

    /// <summary>Takes the set off the engine: its stages, hit and label
    /// source and batches. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.RemoveStage(FramePhase.Layers, this);
        _host.RemoveHitSource(this);
        if (_labels is not null)
        {
            _host.RemoveStage(FramePhase.Labels, _labelsStage!);
            _host.RemoveLabelSource(this);
            _labels.Dispose();
        }
        _host.Scene.Destroy(_batch);
        // The removals reach the renderer in the next frame.
        _host.RequestFrame();
    }

    private sealed class Mark(string id, long key)
    {
        public string Id { get; } = id;
        public long Key { get; } = key;
        public T Payload = null!;
        public MarkLook Look;
        public double Lat = double.NaN;
        public double Lon = double.NaN;
        public WorldPoint World;
        // Where it was last written, its world copy included.
        public WorldPoint Drawn;
        public bool IsDrawn;
        public AtlasSprite? Sprite;
        public int Seen;
    }

    private sealed class LabelsStage(MarkSet<T> set, PlacedLabelBatch labels) : IFrameStage
    {
        public void Run(double t) => labels.Write(set._origin.Value);
    }
}
