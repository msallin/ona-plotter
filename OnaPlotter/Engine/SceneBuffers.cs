using System.Buffers;
using System.Runtime.InteropServices;

namespace OnaPlotter.Engine;

/// <summary>
/// Z-order slots of the scene, bottom to top: the chart tiles, the radar,
/// then the overlays. When adding a slot: insert it at its draw position
/// here; the renderer draws slots in numeric order and needs no other change.
/// </summary>
public enum SceneSlot
{
    BaseCharts = 0,
    WeatherTiles = 1,
    ChartOverlays = 2,
    /// <summary>The names of the vector base map: part of the chart, so
    /// everything the helm steers by lies over them. In a slot of their own,
    /// as the night filter of the charts would leave them unreadable.</summary>
    MapNames = 3,
    /// <summary>Forecast wind over the chart, under the marks of the charts,
    /// the radar and everything the helm steers by.</summary>
    Forecast = 4,
    /// <summary>The marks of the electronic charts: buoys, beacons, lights and
    /// hazards, over every tile and over the forecast, whose arrows would hide
    /// a hazard. In a slot of their own: quads of a tile slot draw with single
    /// coverage, so one symbol would cut a hole in another, and the night
    /// filter of the charts leaves red and green alike.</summary>
    ChartMarks = 5,
    RadarSweep = 6,
    Regions = 7,
    Tracks = 8,
    Routes = 9,
    CpaOverlays = 10,
    Icons = 11,
    Labels = 12,
    EditHandles = 13,
    Measure = 14,
}

/// <summary>Primitive kind of a batch; each is drawn by one GPU program.</summary>
public enum BatchKind
{
    /// <summary>Textured quads: tiles, icons, glyphs.</summary>
    TexturedQuads,
    /// <summary>Polylines with joins, dashes and pixel width.</summary>
    Lines,
    /// <summary>Flat-coloured triangles (fills).</summary>
    Triangles,
    /// <summary>One radar picture: a square sampled in polar form from its
    /// cell textures through its colour table (<see cref="Render.RadarRecord"/>).</summary>
    RadarPolar,
    /// <summary>Flat-coloured triangles that share their vertices through
    /// 16-bit indices (<see cref="Render.IndexedTriangles"/>): fills of many
    /// triangles, in half the memory. Several batches may be parts of one
    /// fill: they share its coverage group, and the one made first lies on
    /// top where they overlap.</summary>
    IndexedTriangles,
}

/// <summary>
/// A scene batch's identity: a small int, the same number C# and the
/// renderer key the batch by (<see cref="Interop.IGlBridge.UploadBatch"/>),
/// so nothing but this number crosses per upload. Made by
/// <see cref="SceneBuffers.Create(SceneSlot, BatchKind)"/>; never reused, so
/// a handle names one batch for the life of its scene, also after the batch
/// was destroyed (a stale handle throws, it never reaches another batch of
/// that scene). Handles of two scenes share one number space, so a handle
/// is only meaningful to the scene that made it.
/// <c>default</c> is <see cref="None"/>.
/// </summary>
public readonly record struct BatchHandle(int Value)
{
    /// <summary>No batch.</summary>
    public static BatchHandle None => default;

    public bool IsNone => Value == 0;

    public override string ToString() => IsNone ? "batch none" : $"batch {Value}";
}

/// <summary>
/// One batch as <see cref="SceneBuffers"/> holds it: its fixed slot, kind
/// and coverage group, and while it is in the scene the float vertex data
/// stored relative to <see cref="Origin"/> (see <see cref="CameraExport"/>).
/// The vertex layout per <see cref="Kind"/> is the renderer contract.
///
/// <para>The scene owns the storage: a pooled array that is rewritten in
/// place on every change and grows only when a change needs more room,
/// so a batch rebuilt at 1 Hz allocates nothing once it has reached its
/// working size. It also shrinks: after <see cref="ShrinkAfterSmallWrites"/>
/// writes in a row that used less than a quarter of it (a track cleared,
/// an AIS crowd gone), it is swapped for a pooled array of the used size,
/// so one busy hour does not pin its peak for the session. Arrays under
/// <see cref="ShrinkMinFloats"/> are never shrunk. <see cref="Vertices"/>
/// is the used part only.</para>
///
/// <para>A batch read from <see cref="SceneChanges.Upserts"/> or
/// <see cref="SceneBuffers.InDrawOrder"/> is live: its data is valid until
/// the next <see cref="SceneBuffers.Set"/>, <see cref="SceneBuffers.Remove"/>
/// or <see cref="SceneBuffers.Destroy"/> of the same handle, so the host
/// uploads the changes it drained before it lets layers set data again.</para>
/// </summary>
public sealed class SceneBatch
{
    /// <summary>Consecutive writes under a quarter of the storage before
    /// it shrinks; writes come on data change, so this is minutes, not
    /// frames, of being small.</summary>
    public const int ShrinkAfterSmallWrites = 8;

    /// <summary>Storage (floats) below which a batch never shrinks: 16 KB
    /// is not worth a copy.</summary>
    public const int ShrinkMinFloats = 4096;

    /// <summary>Coverage group meaning "none": sprites blend over each other.</summary>
    public const int NoCoverage = -1;

    private float[] _buffer = [];
    private int _smallWrites;
    // Parked with its storage and not yet back to a quarter of it: the
    // writes refilling it are not small, or a chunk that starts with one
    // record would give a large parked array back and rent its way up.
    private bool _refilling;

    internal SceneBatch(BatchHandle handle, SceneSlot slot, BatchKind kind, int coverageGroup)
    {
        Handle = handle;
        Slot = slot;
        Kind = kind;
        CoverageGroup = coverageGroup;
    }

    public BatchHandle Handle { get; }

    public SceneSlot Slot { get; }

    public BatchKind Kind { get; }

    /// <summary>
    /// The single-coverage group the batch draws in: pixels of one group are
    /// painted once however its geometry overlaps (see <c>glDraw.js</c>).
    /// The rule is C#'s, fixed when the batch is made: lines and fills are
    /// one group per path (the chunks of a <see cref="ChunkedBatch"/> share
    /// their stream's); a tile layer is one group, so an ancestor under its
    /// loaded children is painted only where they leave a gap; other quads
    /// (sprites) have none, <see cref="NoCoverage"/>, and blend over each
    /// other.
    /// </summary>
    public int CoverageGroup { get; }

    /// <summary>World point the vertices are stored relative to.</summary>
    public WorldPoint Origin { get; private set; }

    /// <summary>Draw order within the slot, lower first; ties keep a
    /// coverage group together, then go by <see cref="Handle"/>, the order
    /// the batches were made in. Base charts
    /// pass their stack z-index so the chart order the helm set is the
    /// paint order.</summary>
    public int Order { get; private set; }

    /// <summary>Floats in use.</summary>
    public int Length { get; private set; }

    /// <summary>Whether the batch has data in the scene (set and not
    /// removed since), so it uploads and draws.</summary>
    public bool InScene { get; internal set; }

    /// <summary>The vertex data, exactly <see cref="Length"/> floats.</summary>
    public ReadOnlySpan<float> Vertices => _buffer.AsSpan(0, Length);

    /// <summary>The used vertex data as bytes, the view the bridge hands
    /// to <c>[JSImport]</c> (which takes <c>Span&lt;byte&gt;</c> and makes it
    /// a <c>MemoryView</c> without copying). Read only by convention:
    /// writing through it would bypass the change tracking.</summary>
    internal Span<byte> VertexBytes => MemoryMarshal.AsBytes(_buffer.AsSpan(0, Length));

    // Position in SceneBuffers._dirty, else -1; lets Remove take it out in
    // O(1). A batch is in there while it is shown and has something pending.
    internal int DirtyIndex = -1;
    // What the renderer's copy of the batch lacks.
    internal PendingUpload Pending;
    // Whether the batch is drawn while it is in the scene (SceneBuffers.Show).
    internal bool Shown = true;
    // The consumer knows this batch (it took an upsert of it, or the batch
    // was removed and set again before the next take), so its removal must
    // be reported: the renderer holds a buffer for it, and a context loss
    // empties the GPU but not this flag.
    internal bool Announced;

    // Bitwise comparison of the used floats: vectorised (float's own
    // Equals is not bitwise, so SequenceEqual over floats is an
    // element loop), and "same bits" is exactly "same upload".
    internal bool Matches(ReadOnlySpan<float> vertices) =>
        Length == vertices.Length && MemoryMarshal.AsBytes(Vertices).SequenceEqual(MemoryMarshal.AsBytes(vertices));

    // The same vertices at another place or order.
    internal void Place(WorldPoint origin, int order)
    {
        Origin = origin;
        Order = order;
    }

    // Storage length in floats: more than Length, as pooled arrays come in
    // powers of two.
    internal int Capacity => _buffer.Length;

    internal void Write(WorldPoint origin, int order, ReadOnlySpan<float> vertices)
    {
        bool small = _buffer.Length >= ShrinkMinFloats && vertices.Length < _buffer.Length / 4;
        if (!small) _refilling = false;
        _smallWrites = small && !_refilling ? _smallWrites + 1 : 0;
        if (vertices.Length > _buffer.Length || _smallWrites >= ShrinkAfterSmallWrites)
        {
            // Copied before the old array goes back: when shrinking, the
            // source may be a span of it.
            var resized = ArrayPool<float>.Shared.Rent(vertices.Length);
            vertices.CopyTo(resized);
            ReturnBuffer();
            _buffer = resized;
            _smallWrites = 0;
        }
        else
        {
            // CopyTo is a memmove, so a source overlapping the storage is fine.
            vertices.CopyTo(_buffer);
        }
        Place(origin, order);
        Length = vertices.Length;
    }

    // Out of the scene: the storage goes back to the pool, or with
    // keepStorage stays for this batch's next Write.
    internal void Detach(bool keepStorage = false)
    {
        if (!keepStorage)
        {
            ReturnBuffer();
            _buffer = [];
        }
        _refilling = keepStorage;
        _smallWrites = 0;
        Length = 0;
    }

    private void ReturnBuffer()
    {
        if (_buffer.Length > 0) ArrayPool<float>.Shared.Return(_buffer);
    }
}

/// <summary>What the renderer's copy of a batch lacks, least first.</summary>
internal enum PendingUpload
{
    Nothing,
    /// <summary>The origin; the vertices are the ones it holds.</summary>
    Origin,
    /// <summary>The whole batch.</summary>
    Data,
}

/// <summary>What changed since the last <see cref="SceneBuffers.TakeChanges"/>:
/// batches to (re)upload or move, handles to free, and whether the draw order
/// changed. One instance is reused per <see cref="SceneBuffers"/>; its
/// spans are valid until the next <see cref="SceneBuffers.TakeChanges"/>.
/// Spans, so iterating them allocates no enumerator.</summary>
public sealed class SceneChanges
{
    private readonly List<SceneBatch> _upserts = [];
    private readonly List<SceneBatch> _moves = [];
    private readonly List<BatchHandle> _removals = [];

    /// <summary>Batches whose data changed, in no particular order: the
    /// upload order does not matter, the draw order is
    /// <see cref="SceneBuffers.InDrawOrder"/>.</summary>
    public ReadOnlySpan<SceneBatch> Upserts => CollectionsMarshal.AsSpan(_upserts);

    /// <summary>Batches the GPU holds with these very vertices, at a new
    /// <see cref="SceneBatch.Origin"/>.</summary>
    public ReadOnlySpan<SceneBatch> Moves => CollectionsMarshal.AsSpan(_moves);

    /// <summary>Batches the GPU holds and must free.</summary>
    public ReadOnlySpan<BatchHandle> Removals => CollectionsMarshal.AsSpan(_removals);

    /// <summary>A batch was added, removed, reordered, shown or hidden (or
    /// the scene was marked dirty): the renderer takes the new
    /// <see cref="SceneBuffers.InDrawOrder"/>. False otherwise, so the draw
    /// list crosses only when it changed.</summary>
    public bool DrawOrderChanged { get; internal set; }

    public bool IsEmpty => _upserts.Count == 0 && _moves.Count == 0 && _removals.Count == 0 && !DrawOrderChanged;

    internal List<SceneBatch> UpsertBuffer => _upserts;
    internal List<SceneBatch> MoveBuffer => _moves;
    internal List<BatchHandle> RemovalBuffer => _removals;
}

/// <summary>
/// The C#-side scene: every batch the layers made, by
/// <see cref="BatchHandle"/>, with change tracking so a batch crosses to the
/// GPU only when its data changed. Per frame only the camera export
/// crosses; layers call <see cref="Set"/> on data change and the host
/// drains <see cref="TakeChanges"/> once per frame.
///
/// <para><b>Lifecycle.</b> A layer makes its batches once
/// (<see cref="Create(SceneSlot, BatchKind)"/>: slot and kind are fixed for
/// the handle's life), sets their data whenever it changes, takes one out
/// of the scene with <see cref="Remove"/> (hidden, or nothing to draw: the
/// handle stays and a later <see cref="Set"/> brings it back; or with
/// <see cref="Park"/>, which keeps its storage for that Set) and gives it
/// up with <see cref="Destroy"/>, after which the handle throws.</para>
///
/// <para><b>Buffer contract.</b> <see cref="Set"/> copies the vertices into
/// the batch's own pooled storage and keeps nothing of the caller's, so a
/// layer builds every version into one reused, growable buffer of its
/// own (or a scratch buffer shared by its batches) and passes the used
/// part, <c>buffer.AsSpan(0, length)</c>. Identical data is a no-op, so a
/// layer can rebuild on every tick without re-uploading; the same
/// vertices at another origin or order move the batch and upload nothing
/// (<see cref="SceneChanges.Moves"/>); changed data is
/// a compare plus a copy of the used floats, no allocation once the
/// batch has grown to its working size. The copy is what makes the
/// compare possible at all (a buffer rewritten in place has nothing left
/// to compare against), and the scene needs it anyway to re-upload after
/// a context loss (<see cref="MarkAllDirty"/>).</para>
///
/// <para><b>Long polylines</b> go through <see cref="ChunkedBatch"/>, so a
/// track that grows by a fix re-uploads its last chunk, not the whole
/// track.</para>
///
/// <para><b>Hidden batches.</b> A layer whose features are mostly out of
/// view hides those batches (<see cref="Show"/>): they keep their data here
/// and in the renderer and cost no draw, and what changed of them uploads
/// only when they are shown.</para>
///
/// <para><b>Draw order</b> is (slot, <see cref="SceneBatch.Order"/>,
/// coverage group, handle), so a group's batches are contiguous within
/// their slot and order, and otherwise batches draw in the order they were
/// made. The whole scene, hidden batches included, is kept sorted and
/// sorted again only when a batch was added, removed or reordered; showing
/// or hiding one only filters it, so a pan that moves features in and out of
/// view costs no sort. <see cref="SceneChanges.DrawOrderChanged"/> tells the
/// renderer when what is drawn changed.</para>
/// </summary>
public sealed class SceneBuffers
{
    private readonly Dictionary<int, SceneBatch> _batches = new();
    private readonly List<SceneBatch> _dirty = [];
    private readonly HashSet<int> _removed = [];
    private readonly SceneChanges _changes = new();
    // Every batch in the scene in draw order, and the shown ones of it.
    private readonly List<SceneBatch> _sorted = [];
    private readonly List<SceneBatch> _drawOrder = [];
    private int _lastHandle;
    private int _inScene;
    // _sorted needs a re-sort, _drawOrder a new filter (a re-sort brings
    // one), and the renderer has not been told.
    private bool _sortedStale;
    private bool _drawOrderStale;
    private bool _drawOrderUnsent;

    /// <summary>Batches in the scene (with data).</summary>
    public int Count => _inScene;

    /// <summary>Batches made and not destroyed, in the scene or not (tests).</summary>
    internal int HandleCount => _batches.Count;

    /// <summary>
    /// Makes a batch of <paramref name="kind"/> in <paramref name="slot"/>;
    /// it is in the scene from its first <see cref="Set"/>. Lines and fills,
    /// and quads in a tile slot, get a coverage group of their own (see
    /// <see cref="SceneBatch.CoverageGroup"/>).
    /// </summary>
    public BatchHandle Create(SceneSlot slot, BatchKind kind) => Create(slot, kind, BatchHandle.None);

    /// <summary>
    /// <see cref="Create(SceneSlot, BatchKind)"/> for one more part of the
    /// path <paramref name="coverageWith"/> draws: the new batch shares its
    /// coverage group, so their overlap is painted once (the chunks of a
    /// <see cref="ChunkedBatch"/>). <see cref="BatchHandle.None"/> starts a
    /// group of its own.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="coverageWith"/>
    /// is not a live batch.</exception>
    public BatchHandle Create(SceneSlot slot, BatchKind kind, BatchHandle coverageWith)
    {
        if (!Enum.IsDefined(slot)) throw new ArgumentOutOfRangeException(nameof(slot), slot, null);
        bool covers = TakesCoverage(slot, kind);
        int shared = coverageWith.IsNone ? SceneBatch.NoCoverage : Live(coverageWith).CoverageGroup;
        var handle = new BatchHandle(checked(++_lastHandle));
        int group = !covers ? SceneBatch.NoCoverage : shared != SceneBatch.NoCoverage ? shared : handle.Value;
        _batches.Add(handle.Value, new SceneBatch(handle, slot, kind, group));
        return handle;
    }

    /// <summary>Slots whose quads are tile layers.</summary>
    public static bool IsTileSlot(SceneSlot slot) =>
        slot is SceneSlot.BaseCharts or SceneSlot.WeatherTiles or SceneSlot.ChartOverlays;

    private static bool TakesCoverage(SceneSlot slot, BatchKind kind) => kind switch
    {
        BatchKind.Lines or BatchKind.Triangles or BatchKind.IndexedTriangles => true,
        BatchKind.TexturedQuads => IsTileSlot(slot),
        // One picture per batch: nothing of it overlaps itself.
        BatchKind.RadarPolar => false,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>The batch behind a live handle.</summary>
    /// <exception cref="InvalidOperationException">The handle is
    /// <see cref="BatchHandle.None"/> or destroyed.</exception>
    public SceneBatch this[BatchHandle handle] => Live(handle);

    /// <summary>Whether <paramref name="handle"/> has data in the scene.</summary>
    public bool Contains(BatchHandle handle) => _batches.TryGetValue(handle.Value, out var b) && b.InScene;

    /// <summary>Reports these removals again on the next
    /// <see cref="TakeChanges"/> (a consumer that failed part way through
    /// the changes it took). A batch set again since is left out: its
    /// upsert replaces it.</summary>
    public void RequeueRemovals(ReadOnlySpan<BatchHandle> removals)
    {
        foreach (var handle in removals)
        {
            if (_batches.TryGetValue(handle.Value, out var batch) && batch.InScene) batch.Announced = true;
            else _removed.Add(handle.Value);
        }
    }

    /// <summary>
    /// Stores a batch's data, putting it in the scene; returns false when it
    /// equals what is stored (origin, order and the bits of every float).
    /// <paramref name="vertices"/> is copied, so
    /// the caller may rewrite its buffer as soon as this returns.
    /// </summary>
    /// <param name="order">Draw order within the slot (see
    /// <see cref="SceneBatch.Order"/>).</param>
    /// <exception cref="InvalidOperationException">The handle is not live.</exception>
    /// <exception cref="ArgumentException">Not a whole batch of
    /// <see cref="BatchKind.IndexedTriangles"/>.</exception>
    public bool Set(BatchHandle handle, WorldPoint origin, ReadOnlySpan<float> vertices, int order = 0)
    {
        var batch = Live(handle);
        if (batch.Kind == BatchKind.IndexedTriangles) Render.IndexedTriangles.ThrowIfNotWhole(vertices);
        if (batch.InScene)
        {
            bool moved = batch.Origin != origin, reordered = batch.Order != order;
            bool same = batch.Matches(vertices);
            if (same && !moved && !reordered) return false;
            if (reordered) DrawOrderChanged(batch);
            if (same)
            {
                batch.Place(origin, order);
                if (moved) Pend(batch, PendingUpload.Origin);
                return true;
            }
        }
        else
        {
            batch.InScene = true;
            _inScene++;
            // Removed and set again before the upload: the upsert replaces
            // the GPU's copy, so no removal goes out and a later Remove
            // must report one.
            batch.Announced = _removed.Remove(handle.Value);
            DrawOrderChanged(batch);
        }
        batch.Write(origin, order, vertices);
        Pend(batch, PendingUpload.Data);
        return true;
    }

    /// <summary>
    /// Shows or hides a batch (shown when made): hidden, it stays in the
    /// scene with its data, is left out of <see cref="InDrawOrder"/>, and what
    /// is set on it uploads when it is shown again. For a feature out of
    /// view, which comes back without an upload unless it changed.
    /// </summary>
    /// <exception cref="InvalidOperationException">The handle is not live.</exception>
    public void Show(BatchHandle handle, bool shown)
    {
        var batch = Live(handle);
        if (batch.Shown == shown) return;
        batch.Shown = shown;
        if (!batch.InScene) return;
        _drawOrderStale = _drawOrderUnsent = true;
        if (!shown) Undirty(batch);
        else if (batch.Pending != PendingUpload.Nothing) Dirty(batch);
    }

    private void Pend(SceneBatch batch, PendingUpload what)
    {
        if (batch.Pending < what) batch.Pending = what;
        if (batch.Shown && batch.DirtyIndex < 0) Dirty(batch);
    }

    private void Dirty(SceneBatch batch)
    {
        batch.DirtyIndex = _dirty.Count;
        _dirty.Add(batch);
    }

    // Swap-remove, so a frame of add-and-remove churn (or many frames of it
    // with no TakeChanges, in a hidden tab) leaves no dead entries behind.
    private void Undirty(SceneBatch batch)
    {
        if (batch.DirtyIndex < 0) return;
        int last = _dirty.Count - 1;
        var moved = _dirty[last];
        _dirty[batch.DirtyIndex] = moved;
        moved.DirtyIndex = batch.DirtyIndex;
        _dirty.RemoveAt(last);
        batch.DirtyIndex = -1;
    }

    /// <summary><see cref="Set"/>, or <see cref="Remove"/> when there is
    /// nothing to draw: for a layer that writes what it has.</summary>
    /// <exception cref="InvalidOperationException">The handle is not live.</exception>
    public void SetOrRemove(BatchHandle handle, WorldPoint origin, ReadOnlySpan<float> vertices, int order = 0)
    {
        if (vertices.IsEmpty) Remove(handle);
        else Set(handle, origin, vertices, order);
    }

    /// <summary>Takes a batch out of the scene and returns its storage to
    /// the pool; the handle stays live for a later <see cref="Set"/>.
    /// Returns false when it was not in the scene (a parked batch's storage
    /// still goes back).</summary>
    /// <exception cref="InvalidOperationException">The handle is not live.</exception>
    public bool Remove(BatchHandle handle) => TakeOut(Live(handle), keepStorage: false);

    /// <summary><see cref="Remove"/>, but the batch keeps its storage for
    /// its next <see cref="Set"/>, which then writes in place (and its
    /// refill does not count toward the shrink until it reaches a quarter
    /// of the storage, so a large array is not given back): for a batch
    /// that is about to carry new data (a <see cref="ChunkedBatch"/> spare),
    /// so a turnover of many batches at once needs no pooled array. The
    /// storage goes with <see cref="Remove"/> or <see cref="Destroy"/>.</summary>
    /// <exception cref="InvalidOperationException">The handle is not live.</exception>
    internal bool Park(BatchHandle handle) => TakeOut(Live(handle), keepStorage: true);

    /// <summary>Takes a batch out of the scene and retires its handle;
    /// returns false when the handle was not live (destroyed already, or
    /// <see cref="BatchHandle.None"/>), so a layer may destroy what it
    /// holds without tracking whether it did.</summary>
    public bool Destroy(BatchHandle handle)
    {
        if (!_batches.Remove(handle.Value, out var batch)) return false;
        TakeOut(batch, keepStorage: false);
        return true;
    }

    private bool TakeOut(SceneBatch batch, bool keepStorage)
    {
        if (!batch.InScene)
        {
            // A parked batch's storage goes on a Remove or Destroy.
            if (!keepStorage) batch.Detach();
            return false;
        }
        batch.InScene = false;
        _inScene--;
        // A batch set and removed in the same frame never reached the GPU.
        if (batch.Announced) _removed.Add(batch.Handle.Value);
        batch.Announced = false;
        batch.Pending = PendingUpload.Nothing;
        Undirty(batch);
        batch.Detach(keepStorage);
        DrawOrderChanged(batch);
        return true;
    }

    /// <summary>Drains the pending changes. With nothing pending it
    /// returns at once, without work or allocation.</summary>
    public SceneChanges TakeChanges()
    {
        var upserts = _changes.UpsertBuffer;
        var moves = _changes.MoveBuffer;
        var removals = _changes.RemovalBuffer;
        upserts.Clear();
        moves.Clear();
        removals.Clear();
        _changes.DrawOrderChanged = _drawOrderUnsent;
        _drawOrderUnsent = false;
        if (_dirty.Count == 0 && _removed.Count == 0) return _changes;
        foreach (var b in _dirty)
        {
            (b.Pending == PendingUpload.Data ? upserts : moves).Add(b);
            b.DirtyIndex = -1;
            b.Pending = PendingUpload.Nothing;
            b.Announced = true;
        }
        _dirty.Clear();
        foreach (int r in _removed) removals.Add(new BatchHandle(r));
        _removed.Clear();
        return _changes;
    }

    /// <summary>Marks every batch in the scene for upload again, a hidden one
    /// for when it is shown (the GPU context was restored and holds nothing).
    /// Removals still to be reported stay: freeing a handle the GPU does not
    /// hold is a no-op.</summary>
    public void MarkAllDirty()
    {
        foreach (var b in _dirty) b.DirtyIndex = -1;
        _dirty.Clear();
        foreach (var b in _batches.Values)
        {
            if (b.InScene) Pend(b, PendingUpload.Data);
        }
        _drawOrderUnsent = _inScene > 0;
    }

    /// <summary>The batches drawn (in the scene and shown) in draw order
    /// (slot, order, coverage group, handle), re-sorted only after a batch was
    /// added, removed or reordered, and filtered again after one was shown or
    /// hidden. Valid until the next
    /// <see cref="Set"/>, <see cref="Show"/>, <see cref="Remove"/> or
    /// <see cref="Destroy"/>.</summary>
    public ReadOnlySpan<SceneBatch> InDrawOrder()
    {
        if (_sortedStale)
        {
            _sorted.Clear();
            foreach (var b in _batches.Values)
                if (b.InScene) _sorted.Add(b);
            _sorted.Sort(BatchDrawOrder);
            _sortedStale = false;
            _drawOrderStale = true;
        }
        if (_drawOrderStale)
        {
            _drawOrder.Clear();
            foreach (var b in _sorted)
                if (b.Shown) _drawOrder.Add(b);
            _drawOrderStale = false;
        }
        return CollectionsMarshal.AsSpan(_drawOrder);
    }

    private SceneBatch Live(BatchHandle handle) =>
        _batches.TryGetValue(handle.Value, out var batch) ? batch
        : throw new InvalidOperationException($"{handle} is not a live batch of this scene");

    // A batch was added, removed or reordered. A hidden one is not drawn,
    // so the renderer need not know, but it takes its place for when it is
    // shown.
    private void DrawOrderChanged(SceneBatch batch)
    {
        _sortedStale = true;
        if (batch.Shown) _drawOrderUnsent = true;
    }

    // A cached Comparison: List.Sort(IComparer) allocates a delegate per call.
    // Within (slot, order) by group key, then handle: a coverage group is
    // keyed by its first handle (a ChunkedBatch's root, made before any
    // chunk), so a stream's chunks stay together even when a chunk is made
    // after another batch of the same slot and order, and everything else
    // keeps the order it was made in.
    private static readonly Comparison<SceneBatch> BatchDrawOrder = static (a, b) =>
    {
        int c = ((int)a.Slot).CompareTo((int)b.Slot);
        if (c != 0) return c;
        c = a.Order.CompareTo(b.Order);
        if (c != 0) return c;
        c = GroupKey(a).CompareTo(GroupKey(b));
        return c != 0 ? c : a.Handle.Value.CompareTo(b.Handle.Value);
    };

    private static int GroupKey(SceneBatch b) => b.CoverageGroup == SceneBatch.NoCoverage ? b.Handle.Value : b.CoverageGroup;
}
