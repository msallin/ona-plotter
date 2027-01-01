using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Ais;

/// <summary>
/// The AIS picture as plain data: every vessel the chart draws, as
/// <c>AisLayerController</c> shaped it, one slot per vessel with its places
/// in world units (<see cref="AisSlot"/>). It renders nothing and decides
/// nothing: classification, colour roles, opacity, label visibility and the
/// CPA band all arrive on the payload; the scene only applies them.
///
/// <para><b>Protocol.</b> <see cref="Apply"/> takes the
/// <see cref="AisUpdatePayload"/> stream of <c>AisLayerController</c>
/// and accepts:
/// <list type="bullet">
/// <item>a full snapshot (<c>baseSeq = -1</c>) always, and it drops every
/// vessel it does not list;</item>
/// <item>a delta only on the sequence held (<see cref="HeldSeq"/>), so
/// after a refusal only a full snapshot is accepted;</item>
/// <item>removals apply before the vessels; an entry's <c>Payload</c>
/// replaces the vessel's whole dynamic state (a null field means absent,
/// not unchanged), and a missing <c>Static</c> keeps the identity
/// held;</item>
/// <item>trails: a whole <c>Trail</c>
/// replaces the held one, otherwise <c>TrailTrim</c> points (clamped to
/// what is held) drop from the head and <c>TrailAppend</c> is appended;
/// a trailing odd element is ignored.</item>
/// </list>
/// The values are the controller's and taken as they come: finite, every
/// point with both coordinates or neither (<see cref="AisVesselPayload"/>,
/// <see cref="AisVesselUpdate"/>).
/// A new vessel without its <c>Static</c> breaks the protocol: the update
/// throws <see cref="ArgumentException"/>, part applied, and the scene holds
/// no sequence until a full snapshot rebuilds the picture. Refusing an
/// update the scene could apply is the layer's call: it answers false
/// without applying.</para>
///
/// <para><b>Fading labels.</b> A stale target fades by
/// <see cref="AisSlot.Opacity"/>; the layer fades the target's labels with
/// it, resolving a placed label's key to its slot
/// (<see cref="AisLabelCandidates.TryResolve"/>).</para>
///
/// <para><b>Slots.</b> Each vessel lives in a slot and keeps its index for
/// life; a removed vessel's slot is reused by a later one, which bumps
/// <see cref="Generation"/>. A reader walks the slots below
/// <see cref="SlotCount"/> and skips those that are not
/// <see cref="IsLive"/>: a free one has nothing to read.</para>
///
/// <para><b>Changes.</b> The scene records what changed per slot until
/// <see cref="TakeChanges"/>, so a layer rebuilds only what moved and an
/// unchanged vessel costs nothing. <see cref="Version"/> changes with
/// every vessel an update carries, for readers that only need to know
/// whether to look.</para>
///
/// <para><b>Costs.</b> Applying a delta costs its entries and removals;
/// a full snapshot also sweeps the slots once. Once the arrays and
/// trails have grown to the working set, applying an update and taking
/// its changes allocate nothing.</para>
///
/// <para>Threading: single-threaded, like the rest of the engine.</para>
/// </summary>
public sealed class AisScene
{
    /// <summary><see cref="HeldSeq"/> while the scene holds no sequence
    /// a delta could apply to.</summary>
    public const int NoSequence = -1;

    private const int InitialSlots = 16;

    /// <summary>Everything held for the vessel in one slot.</summary>
    private struct Slot
    {
        /// <summary>Null for a free slot.</summary>
        public string? Context;
        public int Generation;
        public AisVesselStatic? Static;
        public AisVesselPayload? Payload;
        public AisSlot Derived;
        /// <summary>Null until the slot's first vessel, then reused.</summary>
        public AisTrail? Trail;
        /// <summary>The last full snapshot that listed the vessel, by
        /// <see cref="_snapshots"/>.</summary>
        public long ListedIn;
    }

    private readonly Dictionary<string, int> _slotOf = new(StringComparer.Ordinal);
    private readonly Stack<int> _free = new();
    private Slot[] _slots = [];
    private long _snapshots;

    private readonly AisSceneChangeLog _changes = new();

    /// <summary>Sequence of the last accepted update, or
    /// <see cref="NoSequence"/> before the first and after a refusal.</summary>
    public int HeldSeq { get; private set; } = NoSequence;

    /// <summary>Changes whenever a vessel is added, removed or carried by
    /// an update, also one that says what is held.</summary>
    public long Version { get; private set; }

    /// <summary>Vessels held.</summary>
    public int Count => _slotOf.Count;

    /// <summary>One past the highest slot ever used.</summary>
    public int SlotCount { get; private set; }

    /// <summary>Applies an update if the scene can; see the protocol in
    /// the class summary.</summary>
    /// <returns>False for a delta whose base is not the sequence held (the
    /// scene was rebuilt, or a push was lost); the answer is a full
    /// snapshot.</returns>
    /// <exception cref="ArgumentException">A vessel the scene does not hold
    /// came without its identity.</exception>
    public bool Apply(AisUpdatePayload update)
    {
        if (!update.IsFull && update.BaseSeq != HeldSeq)
        {
            HeldSeq = NoSequence;
            return false;
        }
        // No sequence is held while the update applies; a throw below leaves
        // it so.
        HeldSeq = NoSequence;
        if (update.IsFull) RemoveUnlisted(update.Vessels);
        foreach (var context in update.Removed)
        {
            if (_slotOf.TryGetValue(context, out int slot)) RemoveSlot(slot);
        }
        for (int i = 0; i < update.Vessels.Length; i++)
        {
            ref readonly var entry = ref update.Vessels[i];
            var d = Derive(entry.Payload);
            if (_slotOf.TryGetValue(entry.Payload.Context, out int slot)) Update(slot, in entry, in d);
            else Add(in entry, in d);
        }
        HeldSeq = update.Seq;
        return true;
    }

    /// <summary>The slot holding <paramref name="context"/>.</summary>
    public bool TryGetSlot(string context, out int slot) => _slotOf.TryGetValue(context, out slot);

    /// <summary>True when <paramref name="slot"/> holds a vessel.</summary>
    public bool IsLive(int slot) => (uint)slot < (uint)SlotCount && _slots[slot].Context is not null;

    /// <summary>The vessel's SignalK context.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The slot holds no vessel.</exception>
    public string Context(int slot) => _slots[LiveSlot(slot)].Context!;

    /// <summary>Counts the vessels that have held the slot; a new value
    /// means another vessel, even under the same context.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The slot holds no vessel.</exception>
    public int Generation(int slot) => _slots[LiveSlot(slot)].Generation;

    /// <summary>The identity fields held (the last <c>Static</c> sent).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The slot holds no vessel.</exception>
    public AisVesselStatic Static(int slot) => _slots[LiveSlot(slot)].Static!;

    /// <summary>The last payload record for the vessel: tones, pulse, label,
    /// CPA band and popup values. What <see cref="AisSlot"/> has is there in
    /// the form that is drawn: read <see cref="this[int]"/> instead.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The slot holds no vessel.</exception>
    public AisVesselPayload Payload(int slot) => _slots[LiveSlot(slot)].Payload!;

    /// <summary>The vessel's trail.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The slot holds no vessel.</exception>
    public AisTrail Trail(int slot) => _slots[LiveSlot(slot)].Trail!;

    /// <summary>Where the vessel is drawn, and what of it.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The slot holds no vessel.</exception>
    public ref readonly AisSlot this[int slot] => ref _slots[LiveSlot(slot)].Derived;

    /// <summary>
    /// The changes since the previous call, and a fresh start for the
    /// next window. The spans are valid until the next call.
    /// </summary>
    public AisSceneChanges TakeChanges() => _changes.Take();

    // --- applying -------------------------------------------------------

    private static AisSlot Derive(AisVesselPayload v)
    {
        var cpaPoint = v.CpaOverlay == AisCpaOverlay.None ? null : World(v.CpaPointLat, v.CpaPointLon);
        return new AisSlot
        {
            Position = Projection.ToWorld(v.Lat, v.Lon),
            Rotation = v.RotationRad ?? double.NaN,
            Opacity = (float)v.Opacity,
            VectorEnd = World(v.VectorEndLat, v.VectorEndLon),
            CpaOverlay = cpaPoint is null ? AisCpaOverlay.None : v.CpaOverlay,
            CpaPoint = cpaPoint,
            OwnCpaPoint = cpaPoint is null ? null : World(v.OwnCpaPointLat, v.OwnCpaPointLon),
        };
    }

    private static WorldPoint? World(double? lat, double? lon) =>
        lat is double la && lon is double lo ? Projection.ToWorld(la, lo) : null;

    /// <summary>Removes every vessel a full snapshot does not list.</summary>
    private void RemoveUnlisted(AisVesselUpdate[] vessels)
    {
        _snapshots++;
        foreach (var entry in vessels)
        {
            if (_slotOf.TryGetValue(entry.Payload.Context, out int listed)) _slots[listed].ListedIn = _snapshots;
        }
        for (int slot = 0; slot < SlotCount; slot++)
        {
            if (IsLive(slot) && _slots[slot].ListedIn != _snapshots) RemoveSlot(slot);
        }
    }

    private void Add(in AisVesselUpdate entry, in AisSlot derived)
    {
        string context = entry.Payload.Context;
        var identity = entry.Static
            ?? throw new ArgumentException($"AIS vessel {context} is new to the chart but came without its identity", nameof(entry));
        int slot = _free.TryPop(out int free) ? free : NewSlot();
        _slotOf.Add(context, slot);
        ref var held = ref _slots[slot];
        held.Context = context;
        held.Generation++;
        held.Static = identity;
        held.Payload = entry.Payload;
        held.Derived = derived;
        held.Trail ??= new AisTrail();
        ApplyTrail(held.Trail, in entry, out _);
        Mark(slot, AisSceneChangeExtensions.Everything, 0);
    }

    private void Update(int slot, in AisVesselUpdate entry, in AisSlot derived)
    {
        var v = entry.Payload;
        ref var held = ref _slots[slot];
        var before = held.Payload!;
        ref readonly var drawn = ref held.Derived;
        var what = AisSceneChange.None;

        if (entry.Static is { } identity && !ReferenceEquals(identity, held.Static))
        {
            var known = held.Static!;
            if (identity.ShipColor != known.ShipColor || identity.Beacon != known.Beacon
                || identity.Radar != known.Radar || identity.GlyphCategory != known.GlyphCategory)
                what |= AisSceneChange.Appearance;
            if (identity.Title != known.Title) what |= AisSceneChange.Cpa;
            held.Static = identity;
        }

        if (drawn.Position != derived.Position || !drawn.Rotation.Equals(derived.Rotation)
            || drawn.VectorEnd != derived.VectorEnd)
            what |= AisSceneChange.Position;

        if (before.MarkerTone != v.MarkerTone || before.VectorTone != v.VectorTone
            || before.Pulse != v.Pulse || drawn.Opacity != derived.Opacity)
            what |= AisSceneChange.Appearance;

        // The figures only show on a chip, so they count only with an overlay.
        // An overlay that goes is a change of its own.
        bool chipFigures = derived.CpaOverlay != AisCpaOverlay.None
            && (before.Cpa != v.Cpa || !Nullable.Equals(before.TcpaMin, v.TcpaMin));
        if (before.CpaThreat != v.CpaThreat || drawn.CpaOverlay != derived.CpaOverlay || !Nullable.Equals(drawn.CpaPoint, derived.CpaPoint)
            || drawn.OwnCpaPoint != derived.OwnCpaPoint || chipFigures)
            what |= AisSceneChange.Cpa;

        held.Payload = v;
        held.Derived = derived;
        if (ApplyTrail(held.Trail!, in entry, out long trailFrom)) what |= AisSceneChange.Trail;
        Mark(slot, what, trailFrom);
    }

    /// <summary>Applies an entry's trail fields; returns whether the trail
    /// changed, and in <paramref name="from"/> the number of the first point
    /// that may have: the end it had unless it was replaced.</summary>
    private static bool ApplyTrail(AisTrail trail, in AisVesselUpdate entry, out long from)
    {
        from = trail.End;
        if (entry.Trail is { } whole)
        {
            if (!trail.Replace(whole)) return false;
            from = 0;
            return true;
        }
        int trimmed = trail.TrimHead(entry.TrailTrim);
        int appended = entry.TrailAppend is { } append ? trail.Append(append) : 0;
        return trimmed > 0 || appended > 0;
    }

    private void RemoveSlot(int slot)
    {
        ref var held = ref _slots[slot];
        string context = held.Context!;
        held.Trail!.Clear();
        // What the slot's next vessel takes over; the rest is this one's.
        held = new Slot { Generation = held.Generation, Trail = held.Trail };
        _slotOf.Remove(context);
        _free.Push(slot);

        _changes.Removed(slot, context);
        Version++;
    }

    private void Mark(int slot, AisSceneChange what, long trailFrom)
    {
        if (what != AisSceneChange.None) _changes.Mark(slot, what, trailFrom);
        Version++;
    }

    private int NewSlot()
    {
        if (SlotCount == _slots.Length)
        {
            Array.Resize(ref _slots, Math.Max(InitialSlots, SlotCount * 2));
            _changes.Grow(_slots.Length);
        }
        return SlotCount++;
    }

    private int LiveSlot(int slot) =>
        IsLive(slot) ? slot : throw new ArgumentOutOfRangeException(nameof(slot), slot, "the slot holds no vessel");
}
