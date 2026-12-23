using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Render;

/// <summary>
/// The label atlas: one texture of whole label strings, one entry per
/// distinct (text, <see cref="LabelLook"/>) pair, rasterised by the
/// browser's own text engine (Canvas 2D) at the device pixel ratio, and the
/// <see cref="ILabelMetrics"/> the placer measures labels with.
///
/// <para><b>Why whole strings.</b> Labels draw screen-aligned and at a
/// fixed size, where a bitmap at the exact device ratio is pixel-exact and
/// an SDF buys nothing (its gain is scaling and rotating text); the browser
/// shapes, kerns and falls back across fonts and scripts; and a label is
/// one quad (<see cref="QuadRecord.GlyphTexture"/>) rather than one per
/// glyph.</para>
///
/// <para><b>Per frame</b> it runs in <see cref="FramePhase.Glyphs"/>, after
/// the layers and before <see cref="LabelPlacer.Tick"/>. When a label
/// source's <see cref="ILabelSource.LabelVersion"/> (or the set of
/// sources) changed it reads every candidate, Distress first, then Danger
/// (from the sources' Danger prefixes), then the rest, and every pair it has
/// no entry for is measured and rasterised in that frame: one measure call
/// and one draw call for all of them, each entry uploaded into its own slot.
/// A change to the label set never rebuilds the atlas, and a frame in which
/// no source changed crosses nothing to JS and allocates nothing.</para>
///
/// <para><b>Room.</b> Entries sit on shelves (<see cref="GlyphShelves"/>)
/// in a texture <see cref="MaxWidthPx"/> wide (or the GPU's largest side)
/// whose height grows by rebuilds, up to the GPU's limit
/// (<see cref="IGlBridge.MaxAtlasSize"/>). An entry no source offers any more
/// is stale: it keeps its slot until a new entry needs the room. Each new
/// label, by priority, looks through every stale slot and takes the
/// narrowest that fits, a lower label's before a Distress or Danger one's
/// (the least recently offered of equals). When none fits and the atlas can
/// grow, it compacts: a rebuild that drops every stale entry and sizes the
/// texture to the live set with a quarter to spare. At the largest size:
/// <list type="bullet">
/// <item>a lower label compacts the atlas when an eighth of it is stale (so
/// a crowd coming and going does not rebuild it per departure), else it is
/// left out (unmeasured: the placer drops it after at most one pass);</item>
/// <item>a slot that goes stale reads again, in that frame, every left-out
/// label it could hold;</item>
/// <item>while labels wait, a repack of the live labels may be tried on
/// spare shelves after a frame's labels: when the room or the live set
/// changed since the last trial, when <see cref="AtlasRoomSchedule"/> allows.
/// A compaction is made when it keeps every label holding a slot and takes
/// more in (so it never takes a label's slot away), the host waking for
/// it;</item>
/// <item>a Danger label takes the slot of the lowest live label, a Distress
/// label also that of a Danger one (Danger goes last); a live Distress
/// entry is never evicted. The label that lost its slot is placed again in
/// that frame. With no such slot that fits, the repack is tried in that
/// frame, and made, over lower labels too, when it takes a Distress label or
/// all of them in; one that only takes some of the Danger labels in is made
/// at most once per <see cref="AtlasRoomSchedule.RoomTrialHoldMs"/>.</item>
/// </list>
/// A Distress or Danger label is left out only in the cases of
/// <see cref="LeftOutDangerCount"/>; a full atlas and a left-out
/// Distress or Danger label are each logged once per spell
/// (<see cref="LogGate"/>), and the label layer draws such a label as an
/// empty pill of its look (<see cref="EmptyPill"/>). A left-out label whose
/// priority rises is tried again at once, as is a left-out Distress or Danger
/// one when the priority of one holding a slot falls.</para>
///
/// <para><b>No labels.</b> When the last label goes (a zoom out past the
/// name zoom, the labels toggle, harbour mode) every entry goes stale and
/// keeps its slot, so labels that come back cost nothing: no call crosses,
/// no entry is made. The first frame that runs at least
/// <see cref="EmptyKeepMs"/> of frame time after that, still without labels,
/// frees the texture (a rebuild with no live entry), as does any rebuild
/// meanwhile. No wake is armed for it: a chart at rest without frames keeps
/// the texture until its next frame.</para>
///
/// <para><b>Rebuilds</b> (a new device pixel ratio, a context restore, new
/// looks or theme, a compaction, no labels for <see cref="EmptyKeepMs"/>)
/// re-measure and re-rasterise the live entries, Distress first, then
/// Danger, then the rest by priority in the order the sources offer them
/// (a compaction: every lower label holding a slot before those that wait),
/// into a fresh texture in one upload, in the frame they happen in, so no
/// Danger label goes a frame unmeasured. A compaction measures nothing. With no
/// live entry the texture is freed. <see cref="Version"/> counts rebuilds:
/// every rect may have moved. <see cref="MetricsVersion"/> also moves when
/// entries are added.</para>
///
/// <para><b>Failures.</b> A renderer call that throws leaves the atlas to be
/// rebuilt whole, and the stage asks for the next frame itself (the host's
/// failed-frame limit stops a renderer that keeps throwing). A text the
/// renderer measures as nothing (no live renderer) is tried again in the
/// next frames, twice, before it is left out.</para>
///
/// <para><b>Pending labels.</b> A label the placer marks
/// <see cref="PlacedLabel.IsPending"/> draws the texture its (source, key)
/// last drew while that entry is still in the atlas
/// (<see cref="TryGetRect"/>: a stale entry keeps its slot until the room is
/// needed, the Danger ones last), else <see cref="EmptyPill"/>, a pill of
/// the look kept for as long as any label is offered.</para>
///
/// <para>Not thread safe; the frame loop owns it.</para>
/// </summary>
public sealed partial class GlyphAtlas : ILabelMetrics, IFrameStage, IWakeSource, IDisposable
{
    /// <summary>The widest the texture gets, in device px: wide enough for
    /// a long chip at a ratio of 3 several times over, narrow enough that a
    /// small label set starts at 2048 x 256 (2 MB).</summary>
    public const int MaxWidthPx = 2048;

    /// <summary>The lowest texture height a rebuild picks, in device px.</summary>
    public const int MinHeightPx = 256;

    /// <summary>Clear device px around every entry, so linear filtering at
    /// its edge never reads a neighbour.</summary>
    public const int PaddingPx = 1;

    /// <summary>Slot widths are rounded up to a multiple of this, so a slot
    /// freed by a stale text takes the next text of nearly the same width (a
    /// CPA chip whose figures tick).</summary>
    public const int SlotQuantumPx = 16;

    /// <summary>Width of the empty pill in CSS px; the label layer stretches
    /// it to the pending box.</summary>
    public const float EmptyPillWidthPx = 48;

    /// <summary>Doubles per entry in the draw call's placements: look, x, y,
    /// w, h.</summary>
    public const int PlacementStride = 5;

    /// <summary>At the largest size a lower label compacts the atlas only
    /// when at least this share (1 / n) of it is stale.</summary>
    public const int StaleShareForCompaction = 8;

    /// <summary>Frame time, in ms, the texture outlives the last label: long
    /// enough that a helm zooming out to look ahead and back in, or flicking
    /// the labels off and on, never waits for the labels to be redrawn;
    /// short enough that a chart left without labels gives the memory back.</summary>
    public const double EmptyKeepMs = 30_000;

    /// <summary>Frame time, in ms, with no label waiting for room after which a
    /// full atlas warns again (a new spell).</summary>
    public const double FullRecoveredMs = 10_000;

    /// <summary>Frames a text measured as nothing is tried again before it
    /// is left out.</summary>
    public const int EmptyMeasureRetries = 2;

    private sealed class Entry
    {
        public string Text = "";
        public LabelLook Look;
        public LabelPriority Priority;
        // Its priority at the end of the scan before.
        public LabelPriority PriorityBefore;
        // The scan that last saw a source offer it: the current one means live.
        public long LastSeen;
        // Its place in the reading order of that scan.
        public long Sequence;
        // The box in device px; 0 until measured.
        public int W, H;
        public int SlotX, SlotY, SlotW, SlotH;
        public bool Resident;
        public bool Queued;
        public bool Pill;
        // Tried without finding room, at that priority: read again when a
        // slot it fits goes stale or its priority rises.
        public bool LeftOut;
        public LabelPriority LeftOutPriority;
        // Scans that measured it as nothing, and the last one.
        public int EmptyMeasures;
        public long EmptyMeasuredAt;
        public int Index;
        public AtlasRect Rect;

        public long SlotArea => (long)SlotW * SlotH;

        public bool Measured => W > 0 && H > 0;

        // The slot its box needs, the clear padding included.
        public int NeededW => (W + 2 * PaddingPx + SlotQuantumPx - 1) / SlotQuantumPx * SlotQuantumPx;

        public int NeededH => H + 2 * PaddingPx;
    }

    private readonly record struct GlyphKey(string Text, LabelLook Look);

    private enum PlaceResult : byte
    {
        Placed,
        LeftOut,
        NeedsCompaction,
    }

    // Rebuild order: Distress first, then Danger, then by priority; within
    // a priority, the order the sources offer them. Cached Comparisons
    // (List.Sort(IComparer) wraps the comparer in a new delegate per call),
    // comparing priorities as numbers (Enum.CompareTo boxes both).
    private static readonly Comparison<Entry> RebuildOrder = static (a, b) =>
        a.Priority != b.Priority ? (int)b.Priority - (int)a.Priority : a.Sequence.CompareTo(b.Sequence);

    // Compaction order: Distress and Danger by priority, then every lower
    // label holding a slot, then those that wait, each by priority; within
    // one the holders first, then reading order. So a compaction in this
    // order gives no label's slot to one of its priority or lower that had
    // none, and a waiting lower label that fits only in place of one on the
    // chart keeps no other out. (The orders by size may swap one urgent label
    // for others of its priority, so that fewer are out.)
    private static readonly Comparison<Entry> RoomOrder = static (a, b) =>
        a.Resident != b.Resident && (a.Priority == b.Priority || !(a.Priority.IsNeverDropped() || b.Priority.IsNeverDropped()))
            ? (a.Resident ? -1 : 1)
            : RebuildOrder(a, b);

    // The empty pills, then the tallest first, then the widest: it packs
    // closer than by priority, and a label left out still has its pill.
    private static readonly Comparison<Entry> BySizeOrder = static (a, b) =>
        a.Pill != b.Pill ? (a.Pill ? -1 : 1) : a.H != b.H ? b.H - a.H : a.W != b.W ? b.W - a.W : RoomOrder(a, b);

    // Distress and Danger as one, by size, then the rest: tried when
    // RoomOrder leaves one of them out.
    private static readonly Comparison<Entry> UrgentBySizeOrder = static (a, b) =>
        a.Priority.IsNeverDropped() && b.Priority.IsNeverDropped() ? BySizeOrder(a, b) : RoomOrder(a, b);

    // Distress by size, then Danger by size, then the rest: tried when a
    // Distress label is still out.
    private static readonly Comparison<Entry> DistressBySizeOrder = static (a, b) =>
        a.Priority == b.Priority && a.Priority.IsNeverDropped() ? BySizeOrder(a, b) : RoomOrder(a, b);

    private readonly IGlBridge _bridge;
    private readonly ILogger _logger;
    private readonly Action _onContextRestored;
    private readonly Dictionary<GlyphKey, Entry> _index = [];
    private readonly List<Entry> _entries = [];
    private readonly Stack<Entry> _pool = new();
    private readonly List<Entry> _work = [];
    private readonly List<Entry> _order = [];
    // The stale entries holding a slot, as of the last sweep (one taken or
    // freed since is no longer Resident): what a new label may take.
    private readonly List<Entry> _staleSlots = [];
    private readonly List<ILabelSource> _direct = [];
    private readonly List<ILabelSource> _seenSources = [];
    private readonly List<long> _seenVersions = [];
    private readonly GlyphShelves _shelves = new();
    // Shelves a compaction is tried on before it is made.
    private readonly GlyphShelves _trial = new();
    private readonly AtlasRoomSchedule _room = new();
    private readonly Entry?[] _pills = new Entry?[LabelLooks.Count];
    private readonly LabelLookMetrics[] _lookMetrics = new LabelLookMetrics[LabelLooks.Count];
    private readonly double[] _lookTable = new double[LabelLooks.Count * LabelLooks.Stride];
    private LabelLooks _looks;
    // Texts for the renderer: the marshaller sends a whole array, so the
    // calls of one frame's few new labels use a small one and rebuilds a
    // large one. Both are cleared after each call.
    private string[] _batchTexts = new string[16];
    private string[] _rebuildTexts = new string[16];
    private double[] _lookOf = new double[16];
    private double[] _sizes = new double[32];
    private double[] _placements = new double[16 * PlacementStride];
    private GlEngineHost? _host;
    private int _maxSize = MinHeightPx;
    private int _width;
    private int _height;
    private double _dpr = 1;
    private long _generation;
    private long _sequence;
    // The place in the scan before of the entry this scan read last: an
    // entry behind it has moved up.
    private long _lastSequence;
    private int _live;
    private long _staleArea;
    private long _builtRatioVersion = -1;
    // Frame time of the scan that found no live label; NaN while one is.
    private double _emptySinceMs = double.NaN;
    // This frame's time.
    private double _frameMs;
    private bool _invalid = true;
    private bool _textureHeld;
    private bool _retryScan;
    private LogGate _fullGate = LogGate.UntilRecovered();
    // Frame time since which no label waited for room; NaN while one does.
    private double _fullClearSinceMs = double.NaN;
    private LogGate _dangerGate = LogGate.UntilRecovered();
    private bool _disposed;

    /// <param name="bridge">The renderer that rasterises and holds the texture.</param>
    /// <param name="logger">Where a full atlas is reported.</param>
    /// <param name="looks">The looks; <see cref="LabelLooks.Dark"/> when null.</param>
    public GlyphAtlas(IGlBridge bridge, ILogger logger, LabelLooks? looks = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _looks = looks ?? LabelLooks.Dark;
        _onContextRestored = OnContextRestored;
        UpdateLookMetrics();
    }

    /// <summary>Rebuilds done; a new value means every rect may have moved.</summary>
    public long Version { get; private set; }

    /// <summary>Changes whenever any size may have changed: entries added
    /// or left out, a rebuild.</summary>
    public long MetricsVersion { get; private set; }

    /// <summary>Entries in the texture (live and stale, pills included).</summary>
    public int ResidentCount { get; private set; }

    /// <summary>Live labels the atlas has no room for, after the last frame
    /// that changed it.</summary>
    public int LeftOutCount { get; private set; }

    /// <summary>Of <see cref="LeftOutCount"/>, the Distress and Danger ones.
    /// 0 unless one is wider or taller than the largest atlas, the renderer
    /// measures one as nothing, or no packing tried (by priority, by size)
    /// holds them all.</summary>
    public int LeftOutDangerCount { get; private set; }

    /// <summary>The texture size in device px; 0 x 0 while none is held.</summary>
    public int WidthPx => _width;

    public int HeightPx => _height;

    /// <summary>
    /// Joins <paramref name="host"/>'s frame: the Glyphs stage, the label
    /// sources of its placer (when it has one), the camera's device pixel
    /// ratio and its context restores. Pass this atlas as the host's label
    /// metrics to have it measure the placer's labels.
    /// </summary>
    /// <exception cref="InvalidOperationException">Attached already.</exception>
    public void Attach(GlEngineHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_host is not null) throw new InvalidOperationException("the glyph atlas is attached already");
        _host = host;
        host.Health.ContextRestored += _onContextRestored;
        host.AddStage(FramePhase.Glyphs, this);
        host.AddWakeSource(this);
    }

    /// <summary>Adds a source whose labels the atlas rasterises without
    /// the placer (a layer that draws all its labels itself). A source the
    /// placer has is read from there; do not add it here too.</summary>
    /// <exception cref="InvalidOperationException">Added already, here or
    /// to the placer.</exception>
    public void AddSource(ILabelSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_direct.Contains(source) || IsPlacerSource(source))
            throw new InvalidOperationException("the label source is read by the glyph atlas already");
        _direct.Add(source);
        _host?.RequestFrame();
    }

    public bool RemoveSource(ILabelSource source)
    {
        if (!_direct.Remove(source)) return false;
        _host?.RequestFrame();
        return true;
    }

    /// <summary>Draws every label in <paramref name="looks"/> from the next
    /// frame (the light theme, big type): a rebuild. The facade that draws
    /// labels calls it when the theme or the type size changes.</summary>
    public void SetLooks(LabelLooks looks)
    {
        ArgumentNullException.ThrowIfNull(looks);
        if (ReferenceEquals(looks, _looks)) return;
        _looks = looks;
        UpdateLookMetrics();
        Invalidate();
    }

    /// <summary>The theme's tokens changed (night mode, a high-contrast
    /// switch) under the same looks: the next frame rebuilds, resolving
    /// the colours (<c>--sev-danger</c>, <c>--sev-warn</c>) anew.</summary>
    public void ThemeChanged() => Invalidate();

    private void Invalidate()
    {
        _invalid = true;
        _host?.RequestFrame();
    }

    public bool TryMeasure(string text, LabelLook look, out float widthPx, out float heightPx)
    {
        if (text is not null && _index.TryGetValue(new GlyphKey(text, look), out var e) && e.Resident && !e.Pill)
        {
            widthPx = e.Rect.WidthPx;
            heightPx = e.Rect.HeightPx;
            return true;
        }
        widthPx = heightPx = 0;
        return false;
    }

    /// <exception cref="ArgumentOutOfRangeException">An undefined look.</exception>
    public LabelLookMetrics LookMetrics(LabelLook look) =>
        (uint)look < (uint)_lookMetrics.Length ? _lookMetrics[(int)look] : _looks.MetricsOf(look);

    /// <summary>Where <paramref name="text"/> in <paramref name="look"/> is in
    /// the texture (draw it with <see cref="QuadRecord.GlyphTexture"/>), or
    /// false when it has no entry. Allocation free.</summary>
    public bool TryGetRect(string text, LabelLook look, out AtlasRect rect)
    {
        if (text is not null && _index.TryGetValue(new GlyphKey(text, look), out var e) && e.Resident && !e.Pill)
        {
            rect = e.Rect;
            return true;
        }
        rect = default;
        return false;
    }

    /// <summary>An empty pill of <paramref name="look"/> (its fill and
    /// border, no text), <see cref="EmptyPillWidthPx"/> wide and one label of
    /// the look high, for a pending label with no texture of its own; empty
    /// while the atlas holds none.</summary>
    public AtlasRect EmptyPill(LabelLook look) =>
        (uint)look < (uint)_pills.Length && _pills[(int)look] is { Resident: true } p ? p.Rect : default;

    /// <summary>The frame time of the repack or compaction held back (see
    /// <see cref="AtlasRoomSchedule"/>); null when none is.</summary>
    double? IWakeSource.NextWakeMs => _room.DueAtMs;

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[gl] the label atlas is full at {Width} x {Height} px (at most {Max}): {LeftOut} label(s) left out until there is room")]
    private static partial void LogFull(ILogger logger, int width, int height, int max, int leftOut);

    void IFrameStage.Run(double t)
    {
        var camera = _host?.Camera;
        if (camera is null) return;
        _frameMs = t;
        bool scan = _retryScan | SourcesChanged();
        bool rebuild = _invalid || camera.PixelRatioVersion != _builtRatioVersion;
        // No label for EmptyKeepMs (false while one is live: NaN).
        bool emptyLong = _textureHeld && t - _emptySinceMs >= EmptyKeepMs;
        if (!scan && !rebuild && !emptyLong && !_room.IsDue(t)) return;
        long version = Version;
        int added = 0;
        try
        {
            _retryScan = false;
            if (scan)
            {
                Scan();
                if (_live > 0) _emptySinceMs = double.NaN;
                else if (double.IsNaN(_emptySinceMs)) _emptySinceMs = t;
            }
            // Read after the scan: labels back in this frame keep their slots.
            if (emptyLong && _live == 0) rebuild = true;
            if (rebuild || (_work.Count > 0 && !_textureHeld)) Rebuild(camera, RebuildOrder, remeasureAll: true);
            else if (_work.Count > 0) added = AddWork(camera);
            ConsiderRoom(camera);
            // One upload, however often the frame repacked.
            if (Version == version)
            {
                if (added > 0) DrawAdded(added);
            }
            else if (_textureHeld) DrawAll();
            Report();
        }
        catch
        {
            // Whatever reached the renderer, start over: a rebuild of every
            // live entry, re-read from the sources, in the next frame, asked
            // for here since nothing else may ask (a map at rest).
            _invalid = true;
            _retryScan = true;
            _host?.RequestFrame();
            throw;
        }
        finally
        {
            Array.Clear(_batchTexts, 0, added);
            for (int i = 0; i < _work.Count; i++) _work[i].Queued = false;
            _work.Clear();
        }
        // A text measured as nothing is read again next frame.
        if (_retryScan) _host?.RequestFrame();
    }

    // --- Reading the sources ---------------------------------------------------------

    private LabelPlacer? Placer => _host?.Labels;

    private bool IsPlacerSource(ILabelSource source)
    {
        var placer = Placer;
        if (placer is null) return false;
        for (int i = 0; i < placer.SourceCount; i++)
            if (ReferenceEquals(placer.SourceAt(i), source)) return true;
        return false;
    }

    private int SourceCount => (Placer?.SourceCount ?? 0) + _direct.Count;

    private ILabelSource SourceAt(int index)
    {
        int placed = Placer?.SourceCount ?? 0;
        return index < placed ? Placer!.SourceAt(index) : _direct[index - placed];
    }

    // Whether any source, its version or the set changed since the last
    // look; records what it saw. Allocation free once the lists have grown.
    private bool SourcesChanged()
    {
        int n = SourceCount;
        bool changed = n != _seenSources.Count;
        for (int i = 0; i < n; i++)
        {
            var s = SourceAt(i);
            long v = s.LabelVersion;
            if (i < _seenSources.Count)
            {
                if (ReferenceEquals(_seenSources[i], s) && _seenVersions[i] == v) continue;
                _seenSources[i] = s;
                _seenVersions[i] = v;
            }
            else
            {
                _seenSources.Add(s);
                _seenVersions.Add(v);
            }
            changed = true;
        }
        if (_seenSources.Count > n)
        {
            _seenSources.RemoveRange(n, _seenSources.Count - n);
            _seenVersions.RemoveRange(n, _seenVersions.Count - n);
        }
        return changed;
    }

    // Marks every offered pair live and queues the new ones (and those whose
    // priority rose since they were left out), Distress first, then Danger,
    // then the rest in source order; then sweeps what no source offers.
    private void Scan()
    {
        _generation++;
        _lastSequence = 0;
        int n = SourceCount;
        bool any = false;
        for (int i = 0; i < n && !any; i++) any = SourceAt(i).LabelCandidates.Length > 0;
        if (any)
            for (int look = 0; look < LabelLooks.Count; look++) Visit(PillText((LabelLook)look), (LabelLook)look, LabelPriority.Distress, pill: true);
        for (int i = 0; i < n; i++) VisitPrefix(SourceAt(i), LabelPriority.Distress);
        for (int i = 0; i < n; i++) VisitPrefix(SourceAt(i), LabelPriority.Danger);
        for (int i = 0; i < n; i++)
        {
            var s = SourceAt(i);
            var candidates = s.LabelCandidates;
            int prefix = Math.Min(Math.Max(s.DangerCount, 0), candidates.Length);
            for (int j = 0; j < candidates.Length; j++)
            {
                ref readonly var c = ref candidates[j];
                if (j < prefix && c.Priority.IsNeverDropped()) continue;
                Visit(c.Text, c.Look, c.Priority, pill: false);
            }
        }
        Sweep();
    }

    private void VisitPrefix(ILabelSource source, LabelPriority priority)
    {
        var candidates = source.LabelCandidates;
        int prefix = Math.Min(Math.Max(source.DangerCount, 0), candidates.Length);
        for (int j = 0; j < prefix; j++)
        {
            ref readonly var c = ref candidates[j];
            if (c.Priority == priority) Visit(c.Text, c.Look, priority, pill: false);
        }
    }

    // A pill's key: the empty text for a one-line look, an empty second line
    // for the two-line chips. A candidate's blank text is symbol-only (or
    // nothing to draw), so no candidate shares a pill's key.
    private static string PillText(LabelLook look) => look is LabelLook.CpaDanger or LabelLook.CpaWarn ? "\n" : "";

    private void Visit(string text, LabelLook look, LabelPriority priority, bool pill)
    {
        if (!pill && string.IsNullOrWhiteSpace(text)) return;
        var key = new GlyphKey(text, look);
        if (!_index.TryGetValue(key, out var e))
        {
            e = _pool.Count > 0 ? _pool.Pop() : new Entry();
            e.Text = text;
            e.Look = look;
            e.Priority = e.PriorityBefore = priority;
            e.Pill = pill;
            e.LastSeen = _generation;
            e.Sequence = ++_sequence;
            e.Index = _entries.Count;
            _entries.Add(e);
            _index.Add(key, e);
            if (pill) _pills[(int)look] = e;
            Queue(e);
            return;
        }
        if (e.LastSeen != _generation)
        {
            if (e.LastSeen == _generation - 1)
            {
                if (e.Sequence < _lastSequence) _room.Changed = true;
                _lastSequence = e.Sequence;
            }
            else
            {
                // Back from stale: only one holding a slot outlives a sweep.
                _room.Changed = true;
            }
            e.LastSeen = _generation;
            e.Sequence = ++_sequence;
            e.PriorityBefore = e.Priority;
            e.Priority = priority;
        }
        else if (priority > e.Priority) e.Priority = priority;
        if (!e.Resident && (!e.LeftOut || e.Priority > e.LeftOutPriority)) Queue(e);
    }

    private void Queue(Entry e)
    {
        if (e.Queued) return;
        e.Queued = true;
        _work.Add(e);
    }

    // Stale entries without a slot go; a stale entry in the texture keeps
    // its slot until the room is needed. New stale slots are new room for
    // the labels left out.
    private void Sweep()
    {
        int live = 0;
        long area = 0;
        // The widest and tallest slot gone stale in this sweep.
        int newW = 0, newH = 0;
        // Whether a Distress or Danger label holding a slot fell in priority:
        // a waiting one may take its slot now.
        bool demoted = false;
        _staleSlots.Clear();
        // Backwards: Free moves the last entry, one already looked at, into i.
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            var e = _entries[i];
            if (e.LastSeen == _generation)
            {
                live++;
                // Compared here: a pair offered at two priorities passes
                // through both in every scan.
                if (e.Priority != e.PriorityBefore)
                {
                    _room.Changed = true;
                    demoted |= e.Resident && e.PriorityBefore.IsNeverDropped() && e.Priority < e.PriorityBefore;
                }
                continue;
            }
            if (!e.Resident)
            {
                // One that waited may have kept others out of a repack.
                if (e.Measured) _room.Changed = true;
                Free(e);
            }
            else
            {
                area += e.SlotArea;
                _staleSlots.Add(e);
                if (e.LastSeen == _generation - 1)
                {
                    newW = Math.Max(newW, e.SlotW);
                    newH = Math.Max(newH, e.SlotH);
                }
            }
        }
        if (newW > 0 || demoted)
        {
            // New room: the labels left out that one of the new stale slots
            // could hold are tried again in this frame; all of them once the
            // stale share is due a compaction.
            bool all = newW > 0 && StaleShareReached(area);
            _room.Changed = true;
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                if (e.LastSeen == _generation && !e.Resident && e.Measured
                    && (all || (demoted && e.Priority.IsNeverDropped())
                        || (e.NeededW <= newW && e.NeededH <= newH))) Queue(e);
            }
        }
        _staleArea = area;
        _live = live;
    }

    // --- Adding to the texture --------------------------------------------------------

    // The queued entries, by priority, into free room, stale slots or (at
    // the largest size, Distress and Danger) the slots of lower labels; a
    // compaction when nothing else fits. Each label looks through every
    // stale slot (few: the list of them), so no label is kept out of one
    // that fits it by another that came first. Returns how many it placed,
    // written for DrawAdded; 0 when it compacted.
    private int AddWork(MapCamera camera)
    {
        _work.Sort(RebuildOrder);
        Measure(_work, ref _batchTexts);
        int placed = 0;
        // Grows while it runs: Take queues the label that lost its slot.
        for (int i = 0; i < _work.Count; i++)
        {
            var e = _work[i];
            switch (Place(e))
            {
                case PlaceResult.Placed:
                    EnsurePlacements(ref _batchTexts, placed + 1);
                    WritePlacement(_batchTexts, placed++, e);
                    break;
                case PlaceResult.LeftOut:
                    break;
                case PlaceResult.NeedsCompaction:
                    Array.Clear(_batchTexts, 0, placed);
                    Rebuild(camera, RoomOrder, remeasureAll: false);
                    return 0;
                default:
                    throw new InvalidOperationException($"unknown place result for '{e.Text}'");
            }
        }
        return placed;
    }

    // Draws what AddWork placed, in one call.
    private void DrawAdded(int placed)
    {
        _bridge.DrawLabels(_dpr, _looks.FontFamily, _lookTable, _batchTexts,
            _placements.AsSpan(0, placed * PlacementStride), placed, _width, _height, reset: false);
        // Sizes move only when something is placed: a live label that lost
        // its slot was placed over.
        MetricsVersion++;
    }

    private PlaceResult Place(Entry e)
    {
        if (Unmeasured(e) || TooBig(e)) return PlaceResult.LeftOut;
        int slotW = e.NeededW, slotH = e.NeededH;
        if (_shelves.TryAllocate(slotW, slotH, out int x, out int y, out int shelfH))
        {
            Assign(e, x, y, slotW, shelfH);
            return PlaceResult.Placed;
        }
        if (StaleVictim(slotW, slotH) is { } stale)
        {
            Take(e, stale);
            return PlaceResult.Placed;
        }
        if (_height < _maxSize) return PlaceResult.NeedsCompaction;
        if (e.Priority.IsNeverDropped())
        {
            if (LiveVictim(slotW, slotH, e.Priority) is { } lower)
            {
                Take(e, lower);
                return PlaceResult.Placed;
            }
        }
        else if (StaleShareReached(_staleArea)) return PlaceResult.NeedsCompaction;
        // A repack may still hold it: ConsiderRoom decides after the batch.
        LeaveOut(e);
        return PlaceResult.LeftOut;
    }

    private bool StaleShareReached(long staleArea) => staleArea * StaleShareForCompaction >= (long)_width * _height;

    // At the largest size, labels left out that a compaction would take in
    // (into stale slots or the packing's waste). A repack is tried first, on
    // spare shelves, once something changed that may let it take one in.
    //  - It compacts when the repack is worth it (Trial), when the schedule
    //    allows; a trial or a compaction held back is due then, the host
    //    waking for it.
    //  - No hold for a waiting Distress label, nor for a Danger one that the
    //    repack takes in with every other.
    private void ConsiderRoom(MapCamera camera)
    {
        bool due = _room.IsDue(_frameMs);
        if (!due && !_room.Changed) return;
        var waiting = Waiting();
        if (waiting.All == 0)
        {
            _room.Cancel();
            return;
        }
        if (!due && _room.IsHeld(_frameMs) && waiting.Distress == 0 && !(waiting.Danger > 0 && UrgentFit()))
        {
            _room.WaitForHold();
            return;
        }
        RoomTrials++;
        _room.TrialStarts(_frameMs);
        if (!Trial(waiting, out var missed) || !_room.MayCompact(_frameMs, waiting, missed))
        {
            _order.Clear();
            return;
        }
        Rebuild(camera, order: null, remeasureAll: false);
        // The labels just taken in now hold slots, so a repack in the new
        // order may take in more of those still out.
        if (missed.All > 0) _room.TryAgain();
    }

    // Packs the live labels on the spare shelves, in RoomOrder and, while
    // that leaves Distress or Danger labels out, with these by size, keeping
    // the order that leaves the fewest out. `missed`: what a compaction in it
    // leaves out. Whether it is worth one: no label holding a slot loses it
    // and one more gets in, or fewer Distress or Danger labels are out, over
    // lower ones too; _order then holds the labels in that order.
    private bool Trial(LabelTally waiting, out LabelTally missed)
    {
        OrderLive(RoomOrder);
        missed = Pack(_trial, assign: false, out int heldMissed);
        Comparison<Entry> best = RoomOrder, last = RoomOrder;
        if (missed.AnyUrgent) TryOrder(UrgentBySizeOrder, ref missed, ref heldMissed);
        if (missed.Distress > 0) TryOrder(DistressBySizeOrder, ref missed, ref heldMissed);
        if (!missed.FewerUrgentThan(waiting) && (heldMissed > 0 || missed.All >= waiting.All)) return false;
        if (last != best) _order.Sort(best);
        return true;

        void TryOrder(Comparison<Entry> order, ref LabelTally missed, ref int heldMissed)
        {
            last = order;
            _order.Sort(order);
            var tally = Pack(_trial, assign: false, out int held);
            if (!tally.FewerUrgentThan(missed)) return;
            (missed, heldMissed, best) = (tally, held, order);
        }
    }

    // Whether a repack takes in every live Distress and Danger label, pills
    // included: these alone, packed as Trial packs them ahead of the rest.
    private bool UrgentFit()
    {
        UrgentFitChecks++;
        _order.Clear();
        long area = 0;
        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (e.LastSeen != _generation || !e.Priority.IsNeverDropped() || !Packable(e)) continue;
            _order.Add(e);
            area += (long)e.NeededW * e.NeededH;
        }
        bool fit = area <= (long)_width * _height && (FitIn(RoomOrder) || FitIn(UrgentBySizeOrder));
        _order.Clear();
        return fit;

        bool FitIn(Comparison<Entry> order)
        {
            _order.Sort(order);
            return Pack(_trial, assign: false, out _).All == 0;
        }
    }

    /// <summary>Repacks tried for the stale room (tests).</summary>
    internal int RoomTrials { get; private set; }

    /// <summary>Times the Distress and Danger labels were packed alone, to
    /// know whether they all fit (tests).</summary>
    internal int UrgentFitChecks { get; private set; }

    /// <summary>Whether a repack tried now would compact, regardless of
    /// intervals; for tests that check no such state is left at rest.
    /// Changes nothing.</summary>
    internal bool RepackWouldTakeMore()
    {
        var waiting = Waiting();
        bool more = waiting.All > 0 && Trial(waiting, out _);
        _order.Clear();
        return more;
    }

    /// <summary>Whether a Distress label waits that a repack tried now would
    /// take in, or a Danger one while every Distress and Danger label fits;
    /// for tests that check no frame ends so. Changes nothing.</summary>
    internal bool UrgentLabelWaitsForNothing()
    {
        var waiting = Waiting();
        if (!waiting.AnyUrgent) return false;
        Trial(waiting, out var missed);
        _order.Clear();
        return missed.Distress < waiting.Distress || !missed.AnyUrgent;
    }

    // The live labels that wait. None below the largest size: there a label
    // with no room makes the atlas grow.
    private LabelTally Waiting()
    {
        LabelTally waiting = default;
        if (!AtLargestSize) return waiting;
        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (Waits(e)) waiting.Add(e.Priority);
        }
        return waiting;
    }

    private bool AtLargestSize => _textureHeld && _height >= _maxSize;

    // Whether a live label has no slot and only room keeps it out: a repack
    // could take it in.
    private bool Waits(Entry e) => e.LastSeen == _generation && !e.Resident && Packable(e);

    // Measured and not too big: a compaction measures nothing, so the trial
    // and it pack the same entries.
    private bool Packable(Entry e) => e.Measured && FitsAtlas(e);

    // The live entries into _order, sorted by `order`.
    private void OrderLive(Comparison<Entry> order)
    {
        _order.Clear();
        for (int i = 0; i < _entries.Count; i++)
            if (_entries[i].LastSeen == _generation) _order.Add(_entries[i]);
        _order.Sort(order);
    }

    // _order onto `shelves` sized to the largest atlas, in order: with
    // `assign`, into their slots (a rebuild: one unmeasured or too big is
    // left out, as Place leaves it), else only counted (a compaction tried
    // first; those are skipped). Returns the entries that found no room, of
    // them in `heldMissed` those holding a slot now (a trial's count).
    private LabelTally Pack(GlyphShelves shelves, bool assign, out int heldMissed)
    {
        shelves.Reset(Math.Min(MaxWidthPx, _maxSize), _maxSize);
        LabelTally missed = default;
        heldMissed = 0;
        for (int i = 0; i < _order.Count; i++)
        {
            var e = _order[i];
            if (assign ? Unmeasured(e) || TooBig(e) : !Packable(e)) continue;
            int slotW = e.NeededW, slotH = e.NeededH;
            if (shelves.TryAllocate(slotW, slotH, out int x, out int y, out int shelfH))
            {
                if (assign) Assign(e, x, y, slotW, shelfH);
            }
            else
            {
                missed.Add(e.Priority);
                if (e.Resident) heldMissed++;
                if (assign) LeaveOut(e);
            }
        }
        return missed;
    }

    // A text the renderer measured as nothing (no live renderer): read and
    // measured again in the next frames, then left out. Counted once a scan
    // (a compaction packs it a second time).
    private bool Unmeasured(Entry e)
    {
        if (e.Measured) return false;
        e.W = e.H = 0;
        if (e.EmptyMeasuredAt != _generation)
        {
            e.EmptyMeasuredAt = _generation;
            e.EmptyMeasures++;
        }
        if (e.EmptyMeasures <= EmptyMeasureRetries) _retryScan = true;
        else LeaveOut(e);
        return true;
    }

    private bool TooBig(Entry e)
    {
        if (FitsAtlas(e)) return false;
        LeaveOut(e);
        return true;
    }

    private bool FitsAtlas(Entry e) => e.NeededW <= Math.Min(MaxWidthPx, _maxSize) && e.NeededH <= _maxSize;

    // The stale slot that fits a slotW x slotH entry and goes first: a
    // lower label's before a Distress or Danger one's (their textures are
    // the pending fallback); in each the narrowest (the best fit, so a wide
    // slot stays for a wide label), then the least recently offered.
    private Entry? StaleVictim(int slotW, int slotH)
    {
        Entry? best = null;
        int bestRank = int.MaxValue;
        for (int i = 0; i < _staleSlots.Count; i++)
        {
            var e = _staleSlots[i];
            // Taken or freed in this frame: no longer resident.
            if (!e.Resident || e.SlotW < slotW || !GlyphShelves.Fits(e.SlotH, slotH)) continue;
            int rank = e.Priority.IsNeverDropped() ? 1 : 0;
            if (best is null || rank < bestRank
                || (rank == bestRank && (e.SlotW < best.SlotW || (e.SlotW == best.SlotW && e.LastSeen < best.LastSeen))))
            {
                best = e;
                bestRank = rank;
            }
        }
        return best;
    }

    // The live entry below `below` whose slot fits a slotW x slotH entry and
    // goes first: the lowest priority, then the narrowest slot; never one
    // placed in this frame. For a Distress or Danger label at the largest
    // size.
    private Entry? LiveVictim(int slotW, int slotH, LabelPriority below)
    {
        Entry? best = null;
        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            // Pills rank as Distress, so none is ever below `below`.
            if (!e.Resident || e.Queued || e.LastSeen != _generation || e.Priority >= below
                || e.SlotW < slotW || !GlyphShelves.Fits(e.SlotH, slotH)) continue;
            if (best is null || e.Priority < best.Priority || (e.Priority == best.Priority && e.SlotW < best.SlotW)) best = e;
        }
        return best;
    }

    // `e` takes `victim`'s slot (same shelf, same width); the victim goes,
    // or, live, is placed after `e` in this batch: in free room or a stale
    // slot too narrow or too short for `e`, or, a Danger label, in the slot
    // of a lower one.
    private void Take(Entry e, Entry victim)
    {
        int x = victim.SlotX, y = victim.SlotY, w = victim.SlotW, h = victim.SlotH;
        if (victim.LastSeen == _generation)
        {
            Unassign(victim);
            QueueInOrder(victim);
        }
        else Free(victim);
        Assign(e, x, y, w, h);
    }

    // Into the sorted batch, at its place: behind the label being placed,
    // whose priority is higher.
    private void QueueInOrder(Entry e)
    {
        int at = _work.Count;
        while (at > 0 && RebuildOrder(e, _work[at - 1]) < 0) at--;
        e.Queued = true;
        _work.Insert(at, e);
    }

    // --- Rebuilding ------------------------------------------------------------------

    // Every live entry into fresh shelves sized to them with a quarter to
    // spare, for DrawAll to upload at the frame's end; stale entries go. With
    // no live entry the texture is freed.
    // A full rebuild (`remeasureAll`: a new ratio, looks, a restore) packs
    // in RebuildOrder; a compaction in RoomOrder, measuring nothing (AddWork
    // measured the new ones). No `order`: _order holds the live entries as
    // ConsiderRoom's trial packed them, and the size is not read again, so
    // the rebuild packs exactly what was tried.
    private void Rebuild(MapCamera camera, Comparison<Entry>? order, bool remeasureAll)
    {
        // Ordered while the slots are still known.
        if (order is not null) OrderLive(order);
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            var e = _entries[i];
            if (e.LastSeen != _generation) Free(e);
            else Unassign(e);
        }
        _staleArea = 0;
        _staleSlots.Clear();

        _dpr = camera.DevicePixelRatio > 0 ? camera.DevicePixelRatio : 1;
        _builtRatioVersion = camera.PixelRatioVersion;
        _invalid = false;
        _room.Rebuilt(_frameMs);
        Version++;
        MetricsVersion++;
        if (_order.Count == 0)
        {
            if (_textureHeld) _bridge.DrawLabels(_dpr, _looks.FontFamily, _lookTable, _batchTexts, default, 0, 0, 0, reset: true);
            _textureHeld = false;
            _width = _height = 0;
            _shelves.Reset(0, 0);
            return;
        }

        // Read at every rebuild but one a trial packed for: the GPU may
        // differ after a restore, and a renderer that is not live answers 0.
        if (order is not null) _maxSize = Math.Max(MinHeightPx, _bridge.MaxAtlasSize());
        _looks.WriteTable(_lookTable, _bridge);
        if (remeasureAll)
        {
            for (int i = 0; i < _order.Count; i++) _order[i].W = _order[i].H = 0;
            Measure(_order, ref _rebuildTexts);
        }

        // Rects are written once the height is known, below.
        _width = _height = 0;
        Pack(_shelves, assign: true, out _);
        int width = _shelves.Width;
        int used = _shelves.UsedHeight;
        int height = Math.Min(_maxSize, Math.Max(MinHeightPx, (int)Math.Min(int.MaxValue / 2, NextPowerOfTwo(used + used / 4))));
        _shelves.Resize(height);
        _width = width;
        _height = _shelves.Height;

        for (int i = 0; i < _order.Count; i++)
            if (_order[i].Resident) UpdateRect(_order[i]);
        _order.Clear();
        _textureHeld = true;
    }

    // Draws every entry into a fresh texture, in one call: after a rebuild,
    // when all that hold a slot are live.
    private void DrawAll()
    {
        int placed = 0;
        EnsurePlacements(ref _rebuildTexts, ResidentCount);
        for (int i = 0; i < _entries.Count; i++)
            if (_entries[i].Resident) WritePlacement(_rebuildTexts, placed++, _entries[i]);
        try
        {
            _bridge.DrawLabels(_dpr, _looks.FontFamily, _lookTable, _rebuildTexts,
                _placements.AsSpan(0, placed * PlacementStride), placed, _width, _height, reset: true);
        }
        finally
        {
            Array.Clear(_rebuildTexts, 0, placed);
        }
    }

    // --- Entries ---------------------------------------------------------------------

    // Measures the entries not measured yet, in one call, through `texts`
    // (grown as needed, cleared after).
    private void Measure(List<Entry> entries, ref string[] texts)
    {
        int n = 0;
        for (int i = 0; i < entries.Count; i++)
            if (entries[i].W == 0) n++;
        if (n == 0) return;
        if (texts.Length < n) texts = new string[Math.Max(n, texts.Length * 2)];
        if (_lookOf.Length < n) _lookOf = new double[Math.Max(n, _lookOf.Length * 2)];
        if (_sizes.Length < 2 * n) _sizes = new double[Math.Max(2 * n, _sizes.Length * 2)];
        int k = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.W != 0) continue;
            texts[k] = e.Text;
            _lookOf[k++] = (int)e.Look;
        }
        var sizes = _sizes.AsSpan(0, 2 * n);
        sizes.Clear();
        try
        {
            _bridge.MeasureLabels(_dpr, _looks.FontFamily, _lookTable, texts, _lookOf.AsSpan(0, n), n, sizes);
        }
        finally
        {
            Array.Clear(texts, 0, n);
        }
        k = 0;
        int pill = (int)Math.Ceiling(EmptyPillWidthPx * _dpr);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.W != 0) continue;
            e.W = DevicePx(sizes[2 * k]);
            e.H = DevicePx(sizes[2 * k + 1]);
            if (e.Measured)
            {
                e.EmptyMeasures = 0;
                _room.Changed = true;
                if (e.Pill) e.W = Math.Max(e.W, pill);
            }
            k++;
        }
    }

    private static int DevicePx(double px) => double.IsFinite(px) && px > 0 ? (int)Math.Min(int.MaxValue / 4, Math.Ceiling(px)) : 0;

    private static long NextPowerOfTwo(int n)
    {
        long p = 1;
        while (p < n) p <<= 1;
        return p;
    }

    private void Assign(Entry e, int x, int y, int slotW, int slotH)
    {
        e.SlotX = x;
        e.SlotY = y;
        e.SlotW = slotW;
        e.SlotH = slotH;
        e.Resident = true;
        e.LeftOut = false;
        ResidentCount++;
        if (_height > 0) UpdateRect(e);
    }

    private void Unassign(Entry e)
    {
        if (!e.Resident) return;
        e.Resident = false;
        e.Rect = default;
        ResidentCount--;
    }

    private void LeaveOut(Entry e)
    {
        e.LeftOut = true;
        e.LeftOutPriority = e.Priority;
    }

    private void UpdateRect(Entry e)
    {
        float x = e.SlotX + PaddingPx, y = e.SlotY + PaddingPx;
        e.Rect = new AtlasRect(x / _width, y / _height, (x + e.W) / _width, (y + e.H) / _height,
            (float)(e.W / _dpr), (float)(e.H / _dpr));
    }

    private void Free(Entry e)
    {
        if (e.Resident && e.LastSeen != _generation) _staleArea -= e.SlotArea;
        Unassign(e);
        _index.Remove(new GlyphKey(e.Text, e.Look));
        int last = _entries.Count - 1;
        var moved = _entries[last];
        _entries[e.Index] = moved;
        moved.Index = e.Index;
        _entries.RemoveAt(last);
        if (e.Pill && ReferenceEquals(_pills[(int)e.Look], e)) _pills[(int)e.Look] = null;
        e.Text = "";
        e.W = e.H = 0;
        e.Pill = false;
        e.Queued = false;
        e.LeftOut = false;
        e.EmptyMeasures = 0;
        e.EmptyMeasuredAt = 0;
        _pool.Push(e);
    }

    // Keeps what a batch has written so far.
    private void EnsurePlacements(ref string[] texts, int count)
    {
        if (_placements.Length < count * PlacementStride)
            Array.Resize(ref _placements, Math.Max(count, 2 * _placements.Length / PlacementStride) * PlacementStride);
        if (texts.Length < count) Array.Resize(ref texts, Math.Max(count, texts.Length * 2));
    }

    private void WritePlacement(string[] texts, int at, Entry e)
    {
        texts[at] = e.Text;
        var p = _placements.AsSpan(at * PlacementStride, PlacementStride);
        p[0] = (int)e.Look;
        p[1] = e.SlotX + PaddingPx;
        p[2] = e.SlotY + PaddingPx;
        p[3] = e.W;
        p[4] = e.H;
    }

    // --- Reporting -------------------------------------------------------------------

    private void Report()
    {
        // `waiting`: those only the full atlas keeps out, not one too big for
        // any or measured as nothing.
        int leftOut = 0, danger = 0, waiting = 0;
        bool largest = AtLargestSize;
        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (e.Resident || e.Pill || e.LastSeen != _generation) continue;
            leftOut++;
            if (e.Priority.IsNeverDropped()) danger++;
            if (largest && Waits(e)) waiting++;
        }
        LeftOutCount = leftOut;
        LeftOutDangerCount = danger;
        // A spell of a full atlas ends once no label has waited for
        // FullRecoveredMs: texts churning at the edge log it once. While a
        // compaction is due they may only be waiting for it; its
        // frame reports again.
        // (Read before the spell is ended: nothing reports during a rest.)
        if (_frameMs - _fullClearSinceMs >= FullRecoveredMs) _fullGate.Recover();
        if (waiting > 0)
        {
            _fullClearSinceMs = double.NaN;
            if (_room.DueAtMs is null && _fullGate.ShouldLog()) LogFull(_logger, _width, _height, _maxSize, waiting);
        }
        else if (double.IsNaN(_fullClearSinceMs)) _fullClearSinceMs = _frameMs;
        if (danger == 0) _dangerGate.Recover();
        else if (_dangerGate.ShouldLog())
            _logger.LogHandledError($"[gl] {danger} distress or danger label(s) do not fit the label atlas and draw as empty pills");
    }

    private void UpdateLookMetrics()
    {
        for (int look = 0; look < LabelLooks.Count; look++) _lookMetrics[look] = _looks.MetricsOf((LabelLook)look);
    }

    private void OnContextRestored()
    {
        // The texture went with the context.
        _textureHeld = false;
        _invalid = true;
    }

    /// <summary>Leaves the host's frame; the texture goes with the renderer.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_host is null) return;
        _host.Health.ContextRestored -= _onContextRestored;
        _host.RemoveStage(FramePhase.Glyphs, this);
        _host.RemoveWakeSource(this);
    }
}
