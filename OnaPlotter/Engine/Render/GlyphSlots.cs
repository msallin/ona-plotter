using System.Numerics;
using OnaPlotter.Engine.Map.Labels;

namespace OnaPlotter.Engine.Render;

/// <summary>What <see cref="GlyphSlots.Place"/> did with a label.</summary>
internal enum SlotResult : byte
{
    Placed,
    /// <summary>No slot, unless a repack finds one.</summary>
    LeftOut,
    /// <summary>The texture has to grow or drop its stale entries first.</summary>
    NeedsCompaction,
}

/// <summary>
/// The slots of <see cref="GlyphAtlas"/>'s texture: which one a label gets,
/// whose it may take, and how all of them are packed afresh. It knows measured
/// boxes, priorities and which scan last saw a label; the atlas reads the
/// sources, measures, draws and decides when to compact.
/// <para>The entries are the atlas's: it hands them in where a rule looks at
/// all of them, and frees or places again what <see cref="Place"/>
/// displaced.</para>
/// <para>Allocation free once its lists have grown. Not thread safe.</para>
/// </summary>
internal sealed class GlyphSlots
{
    /// <summary>At the largest size a lower label compacts the atlas only
    /// when at least this share (1 / n) of it is stale.</summary>
    public const int StaleShareForCompaction = 8;

    // Cached Comparisons (List.Sort(IComparer) wraps the comparer in a new
    // delegate per call), comparing priorities as numbers (Enum.CompareTo
    // boxes both).
    /// <summary>Distress first, then Danger, then by priority; within a
    /// priority, the order the sources offer them.</summary>
    public static readonly Comparison<GlyphEntry> RebuildOrder = static (a, b) =>
        a.Priority != b.Priority ? (int)b.Priority - (int)a.Priority : a.Sequence.CompareTo(b.Sequence);

    /// <summary>The order of a compaction: Distress and Danger by priority,
    /// then every lower label holding a slot, then those that wait, each by
    /// priority; within one the holders first, then reading order. So a
    /// compaction gives no label's slot to one of its priority or lower that
    /// had none, and a waiting lower label that fits only in place of one on
    /// the chart keeps no other out.</summary>
    public static readonly Comparison<GlyphEntry> RoomOrder = static (a, b) =>
        a.Resident != b.Resident && (a.Priority == b.Priority || !(a.Priority.IsNeverDropped() || b.Priority.IsNeverDropped()))
            ? (a.Resident ? -1 : 1)
            : RebuildOrder(a, b);

    private readonly GlyphShelves _shelves = new();
    // Shelves a compaction is tried on before it is made.
    private readonly GlyphShelves _trial = new();
    // The stale entries holding a slot, as of the last scan (one taken or
    // freed since is no longer Resident): what a new label may take.
    private readonly List<GlyphEntry> _stale = [];
    private long _staleArea;
    // What LiveInOrder returns, reused.
    private readonly List<GlyphEntry> _order = [];
    private long _generation;
    private int _maxWidth;
    private double _dpr = 1;

    /// <summary>The texture's size in device px; 0 x 0 without one.</summary>
    public int Width { get; private set; }

    public int Height { get; private set; }

    /// <summary>The tallest the texture gets.</summary>
    public int MaxHeight { get; private set; }

    /// <summary>Entries holding a slot.</summary>
    public int ResidentCount { get; private set; }

    /// <summary>Whether so much of the texture is stale that a lower label
    /// may compact it at its largest size.</summary>
    public bool StaleShareReached => _staleArea * StaleShareForCompaction >= (long)Width * Height;

    private bool AtLargestSize => Height > 0 && Height >= MaxHeight;

    /// <summary>The largest texture, for the next pack.</summary>
    public void SetLargest(int width, int height)
    {
        _maxWidth = width;
        MaxHeight = height;
    }

    /// <summary>The sources are read again: an entry is live from now on when
    /// its <see cref="GlyphEntry.LastSeen"/> is <paramref name="generation"/>.
    /// The stale ones holding a slot follow by <see cref="AddStale"/>.</summary>
    public void BeginScan(long generation)
    {
        _generation = generation;
        _stale.Clear();
        _staleArea = 0;
    }

    public void AddStale(GlyphEntry e)
    {
        _stale.Add(e);
        _staleArea += e.SlotArea;
    }

    // --- Placing one -----------------------------------------------------------------

    /// <summary>Gives a measured entry a slot: free room, else a stale one,
    /// else, at the largest size and for a Distress or Danger label, that of a
    /// lower label. Each label looks through every stale slot (they are few),
    /// so none is kept out of one that fits it by another that came
    /// first.</summary>
    /// <param name="e">The entry; without a slot.</param>
    /// <param name="entries">All entries.</param>
    /// <param name="displaced">The entry whose slot it took, which has none
    /// now: a stale one to free, or a live one to place again.</param>
    public SlotResult Place(GlyphEntry e, ReadOnlySpan<GlyphEntry> entries, out GlyphEntry? displaced)
    {
        displaced = null;
        if (!FitsAtlas(e))
        {
            e.LeaveOut();
            return SlotResult.LeftOut;
        }
        int slotW = e.NeededW, slotH = e.NeededH;
        if (_shelves.TryAllocate(slotW, slotH, out int x, out int y, out int shelfH))
        {
            Assign(e, x, y, slotW, shelfH);
            return SlotResult.Placed;
        }
        displaced = StaleVictim(slotW, slotH);
        if (displaced is null)
        {
            if (Height < MaxHeight) return SlotResult.NeedsCompaction;
            if (e.Priority.IsNeverDropped()) displaced = LiveVictim(entries, slotW, slotH, e.Priority);
            else if (StaleShareReached) return SlotResult.NeedsCompaction;
        }
        if (displaced is null)
        {
            e.LeaveOut();
            return SlotResult.LeftOut;
        }
        // The same shelf, the same width.
        Unassign(displaced);
        Assign(e, displaced.SlotX, displaced.SlotY, displaced.SlotW, displaced.SlotH);
        return SlotResult.Placed;
    }

    // The stale slot that fits a slotW x slotH entry and goes first: a
    // lower label's before a Distress or Danger one's (their textures are
    // the pending fallback); in each the narrowest (the best fit, so a wide
    // slot stays for a wide label), then the least recently offered.
    private GlyphEntry? StaleVictim(int slotW, int slotH)
    {
        GlyphEntry? best = null;
        int bestRank = int.MaxValue;
        foreach (var e in _stale)
        {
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
    // placed in this frame.
    private GlyphEntry? LiveVictim(ReadOnlySpan<GlyphEntry> entries, int slotW, int slotH, LabelPriority below)
    {
        GlyphEntry? best = null;
        foreach (var e in entries)
        {
            // Pills rank as Distress, so none is ever below `below`.
            if (!e.Resident || e.Queued || !IsLive(e) || e.Priority >= below
                || e.SlotW < slotW || !GlyphShelves.Fits(e.SlotH, slotH)) continue;
            if (best is null || e.Priority < best.Priority || (e.Priority == best.Priority && e.SlotW < best.SlotW)) best = e;
        }
        return best;
    }

    // --- Packing all -----------------------------------------------------------------

    /// <summary>The live entries, sorted: a list this reuses, valid until the
    /// next call or <see cref="Trial"/>.</summary>
    public List<GlyphEntry> LiveInOrder(ReadOnlySpan<GlyphEntry> entries, Comparison<GlyphEntry> order)
    {
        _order.Clear();
        foreach (var e in entries)
            if (IsLive(e)) _order.Add(e);
        _order.Sort(order);
        return _order;
    }

    /// <summary>The live labels that wait for room. None below the largest
    /// size: there a label with no room makes the texture grow.</summary>
    public LabelTally Waiting(ReadOnlySpan<GlyphEntry> entries)
    {
        LabelTally waiting = default;
        foreach (var e in entries)
            if (Waits(e)) waiting.Add(e.Priority);
        return waiting;
    }

    /// <summary>Whether a live label has no slot and only the full texture
    /// keeps it out: a repack could take it in.</summary>
    public bool Waits(GlyphEntry e) => AtLargestSize && IsLive(e) && !e.Resident && Packable(e);

    /// <summary>
    /// Packs the live labels in <see cref="RoomOrder"/> on spare shelves, at
    /// the largest size; changes no slot. Returns them in that order, for
    /// <see cref="Repack"/> to pack just so (see <see cref="LiveInOrder"/> for
    /// how long it is valid), or null when it is not worth it: it is when no
    /// label holding a slot loses it and one more gets in, or when fewer
    /// Distress or Danger labels are out, over lower ones too.
    /// </summary>
    /// <param name="entries">All entries.</param>
    /// <param name="waiting">The labels that wait now.</param>
    /// <param name="missed">Those a repack leaves out.</param>
    public List<GlyphEntry>? Trial(ReadOnlySpan<GlyphEntry> entries, LabelTally waiting, out LabelTally missed)
    {
        var order = LiveInOrder(entries, RoomOrder);
        _trial.Reset(_maxWidth, MaxHeight);
        missed = default;
        bool holderMissed = false;
        foreach (var e in order)
        {
            if (!Packable(e) || _trial.TryAllocate(e.NeededW, e.NeededH, out _, out _, out _)) continue;
            missed.Add(e.Priority);
            holderMissed |= e.Resident;
        }
        return missed.FewerUrgentThan(waiting) || (!holderMissed && missed.All < waiting.All) ? order : null;
    }

    /// <summary>Gives the entries of <paramref name="order"/>, none of which
    /// holds a slot, new ones in a texture sized to them with a quarter to
    /// spare; those that find no room are left out.</summary>
    /// <param name="order">Measured entries, the first to get a slot first.</param>
    /// <param name="dpr">Device px per CSS px.</param>
    public void Repack(List<GlyphEntry> order, double dpr)
    {
        Clear();
        _dpr = dpr;
        _shelves.Reset(_maxWidth, MaxHeight);
        foreach (var e in order)
        {
            if (FitsAtlas(e) && _shelves.TryAllocate(e.NeededW, e.NeededH, out int x, out int y, out int shelfH))
                Assign(e, x, y, e.NeededW, shelfH);
            else e.LeaveOut();
        }
        int used = _shelves.UsedHeight;
        _shelves.Resize((int)Math.Min(MaxHeight, Math.Max(GlyphAtlas.MinHeightPx, BitOperations.RoundUpToPowerOf2((uint)(used + used / 4)))));
        Width = _shelves.Width;
        Height = _shelves.Height;
        foreach (var e in order)
            if (e.Resident) UpdateRect(e);
    }

    /// <summary>No texture and no room, for when no entry holds a
    /// slot.</summary>
    public void Clear()
    {
        _stale.Clear();
        _staleArea = 0;
        Width = Height = 0;
        _shelves.Reset(0, 0);
    }

    // --- Entries ---------------------------------------------------------------------

    /// <summary>Takes an entry's slot, if it has one, without making it free
    /// room: that comes with the next repack.</summary>
    public void Unassign(GlyphEntry e)
    {
        if (!e.Resident) return;
        if (!IsLive(e)) _staleArea -= e.SlotArea;
        e.Resident = false;
        e.Rect = default;
        ResidentCount--;
    }

    private void Assign(GlyphEntry e, int x, int y, int slotW, int slotH)
    {
        e.SlotX = x;
        e.SlotY = y;
        e.SlotW = slotW;
        e.SlotH = slotH;
        e.Resident = true;
        e.LeftOut = false;
        ResidentCount++;
        // In a repack the height comes last, and the rects with it.
        if (Height > 0) UpdateRect(e);
    }

    private void UpdateRect(GlyphEntry e)
    {
        float x = e.SlotX + GlyphAtlas.PaddingPx, y = e.SlotY + GlyphAtlas.PaddingPx;
        e.Rect = new AtlasRect(x / Width, y / Height, (x + e.W) / Width, (y + e.H) / Height,
            (float)(e.W / _dpr), (float)(e.H / _dpr));
    }

    private bool IsLive(GlyphEntry e) => e.LastSeen == _generation;

    // A compaction measures nothing, so the trial and it pack the same entries.
    private bool Packable(GlyphEntry e) => e.Measured && FitsAtlas(e);

    private bool FitsAtlas(GlyphEntry e) => e.NeededW <= _maxWidth && e.NeededH <= MaxHeight;
}
