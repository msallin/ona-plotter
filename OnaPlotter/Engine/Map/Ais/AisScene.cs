using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Ais;

/// <summary>
/// The AIS picture as plain data: every vessel the chart
/// draws, as <c>AisLayerController</c> shaped it, in world units
/// and laid out struct-of-arrays so a layer packs sprites, lines and
/// labels straight from spans. It renders nothing and decides nothing:
/// classification, colour roles, opacity, label visibility and the CPA
/// band all arrive on the payload; the scene only applies them.
///
/// <para><b>Protocol.</b> <see cref="Apply"/> takes the
/// <see cref="AisUpdatePayload"/> stream of <c>AisLayerController</c>
/// and accepts:
/// <list type="bullet">
/// <item>a full snapshot (<c>baseSeq = -1</c>) always, and it drops every
/// vessel it does not list;</item>
/// <item>a delta only on the sequence held (<see cref="HeldSeq"/>), so
/// after a refusal only a full snapshot is accepted;</item>
/// <item>removals apply before the vessels; an entry replaces the
/// vessel's whole dynamic state (a null field means absent, not
/// unchanged), and a missing <c>Static</c> keeps the identity held;</item>
/// <item>trails: a whole <c>Trail</c>
/// replaces the held one, otherwise <c>TrailTrim</c> points (clamped to
/// what is held) drop from the head and <c>TrailAppend</c> is appended;
/// a trailing odd element is ignored.</item>
/// </list>
/// The values are the controller's and taken as they come: finite, every
/// point with both coordinates or neither (<see cref="AisVesselPayload"/>).
/// A new vessel without its <c>Static</c> breaks the protocol: the update
/// throws <see cref="ArgumentException"/>, part applied, and the scene holds
/// no sequence until a full snapshot rebuilds the picture. Refusing an
/// update the scene could apply is the layer's call: it answers false
/// without applying.</para>
///
/// <para><b>Fading labels.</b> A stale target fades by
/// <see cref="Opacities"/>; the layer fades the target's labels with it,
/// resolving a placed label's key to its slot
/// (<see cref="AisLabelCandidates.TryResolve"/>).</para>
///
/// <para><b>Slots.</b> Each vessel lives in a slot, an index into every
/// per-vessel span. A slot keeps its index for the vessel's life; a
/// removed vessel's slot is reused by a later one, which bumps
/// <see cref="Generation"/>. Spans are <see cref="SlotCount"/> long and
/// free slots hold defaults, so readers skip slots that are not
/// <see cref="IsLive"/>.</para>
///
/// <para><b>Changes.</b> The scene records what changed per slot until
/// <see cref="TakeChanges"/>, so a layer rebuilds only what moved and an
/// unchanged vessel costs nothing. <see cref="Version"/> changes with any
/// change, for readers that only need to know whether to look.</para>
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

    private readonly Dictionary<string, int> _slotOf = new(StringComparer.Ordinal);
    private int[] _free = [];
    private int _freeCount;

    // Per-slot state. _context is null for a free slot.
    private string?[] _context = [];
    private int[] _generation = [];
    private AisVesselStatic?[] _static = [];
    private AisVesselPayload?[] _payload = [];
    private WorldPoint[] _position = [];
    private double[] _rotation = [];
    private AisTone[] _markerTone = [];
    private AisTone[] _vectorTone = [];
    private bool[] _pulse = [];
    private float[] _opacity = [];
    private AisLabel[] _label = [];
    private bool[] _hasVector = [];
    private WorldPoint[] _vectorEnd = [];
    private Cpa.Threat[] _cpaBand = [];
    private AisCpaOverlay[] _cpaOverlay = [];
    private WorldPoint[] _cpaPoint = [];
    private bool[] _hasOwnCpaPoint = [];
    private WorldPoint[] _ownCpaPoint = [];
    private AisTrail?[] _trail = [];

    private readonly AisSceneChangeLog _changes = new();

    // The stamp that marks the slots a full snapshot lists.
    private int[] _listedStamp = [];
    private int _stamp;

    /// <summary>An entry's values in world units, the form the scene holds.</summary>
    private struct Derived
    {
        public WorldPoint Position;
        public double Rotation;
        public float Opacity;
        public bool HasVector;
        public WorldPoint VectorEnd;
        public AisCpaOverlay Overlay;
        public WorldPoint CpaPoint;
        public bool HasOwnCpaPoint;
        public WorldPoint OwnCpaPoint;
    }

    /// <summary>Sequence of the last accepted update, or
    /// <see cref="NoSequence"/> before the first and after a refusal.</summary>
    public int HeldSeq { get; private set; } = NoSequence;

    /// <summary>Changes whenever any vessel is added, removed or changed.</summary>
    public long Version { get; private set; }

    /// <summary>Vessels held.</summary>
    public int Count => _slotOf.Count;

    /// <summary>Length of every per-slot span: one past the highest slot
    /// ever used.</summary>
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
        // Held again once the whole update is in.
        HeldSeq = NoSequence;
        if (update.IsFull) RemoveUnlisted(update.Vessels);
        foreach (var context in update.Removed)
        {
            if (_slotOf.TryGetValue(context, out int slot)) RemoveSlot(slot);
        }
        foreach (var v in update.Vessels)
        {
            var d = Derive(v);
            if (_slotOf.TryGetValue(v.Context, out int slot)) Update(slot, v, in d);
            else Add(v, in d);
        }
        HeldSeq = update.Seq;
        return true;
    }

    /// <summary>The slot holding <paramref name="context"/>.</summary>
    public bool TryGetSlot(string context, out int slot) => _slotOf.TryGetValue(context, out slot);

    /// <summary>True when <paramref name="slot"/> holds a vessel.</summary>
    public bool IsLive(int slot) => (uint)slot < (uint)SlotCount && _context[slot] is not null;

    /// <summary>The vessel's SignalK context.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The slot holds no vessel.</exception>
    public string Context(int slot) => _context[LiveSlot(slot)]!;

    /// <summary>Counts the vessels that have held the slot; a new value
    /// means another vessel, even under the same context.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The slot holds no vessel.</exception>
    public int Generation(int slot) => _generation[LiveSlot(slot)];

    /// <summary>The identity fields held (the last <c>Static</c> sent).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The slot holds no vessel.</exception>
    public AisVesselStatic Static(int slot) => _static[LiveSlot(slot)]!;

    /// <summary>The last payload record for the vessel, for popup values
    /// the scene does not model. Its <c>Static</c> and trail fields are
    /// wire deltas: read <see cref="Static(int)"/> and
    /// <see cref="Trail(int)"/> instead.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The slot holds no vessel.</exception>
    public AisVesselPayload Payload(int slot) => _payload[LiveSlot(slot)]!;

    /// <summary>The vessel's trail.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The slot holds no vessel.</exception>
    public AisTrail Trail(int slot) => _trail[LiveSlot(slot)]!;

    /// <summary>Marker positions in world units (X in 0..1, not unwrapped).</summary>
    public ReadOnlySpan<WorldPoint> Positions => _position.AsSpan(0, SlotCount);

    /// <summary>Marker rotation in radians (COG, else heading), NaN for
    /// a marker that is not rotated (SART beacons, targets with
    /// neither).</summary>
    public ReadOnlySpan<double> Rotations => _rotation.AsSpan(0, SlotCount);

    public ReadOnlySpan<AisTone> MarkerTones => _markerTone.AsSpan(0, SlotCount);

    public ReadOnlySpan<AisTone> VectorTones => _vectorTone.AsSpan(0, SlotCount);

    /// <summary>CPA-alarm pulse ring around the marker.</summary>
    public ReadOnlySpan<bool> Pulses => _pulse.AsSpan(0, SlotCount);

    /// <summary>Marker opacity 0..1 (1 for a fresh target).</summary>
    public ReadOnlySpan<float> Opacities => _opacity.AsSpan(0, SlotCount);

    /// <summary>The sender's name label: hidden, drawn subject to the
    /// chart-wide gates (harbour mode, the labels toggle, zoom) a label
    /// source applies on top, or drawn through them
    /// (<see cref="AisLabel.Always"/>, a distress beacon's).</summary>
    public ReadOnlySpan<AisLabel> Labels => _label.AsSpan(0, SlotCount);

    /// <summary>Whether a COG vector is drawn (<see cref="VectorEnds"/>).</summary>
    public ReadOnlySpan<bool> HasVector => _hasVector.AsSpan(0, SlotCount);

    /// <summary>COG-vector end in world units where <see cref="HasVector"/>.</summary>
    public ReadOnlySpan<WorldPoint> VectorEnds => _vectorEnd.AsSpan(0, SlotCount);

    /// <summary>The CPA threat band; it drives label priority, and may be
    /// raised with no overlay drawn.</summary>
    public ReadOnlySpan<Cpa.Threat> CpaBands => _cpaBand.AsSpan(0, SlotCount);

    /// <summary>Closing-encounter overlay drawn: red for
    /// <see cref="AisCpaOverlay.Alarm"/>, amber for
    /// <see cref="AisCpaOverlay.Warn"/>.</summary>
    public ReadOnlySpan<AisCpaOverlay> CpaOverlays => _cpaOverlay.AsSpan(0, SlotCount);

    /// <summary>The target's position at TCPA where the overlay is not
    /// <see cref="AisCpaOverlay.None"/>.</summary>
    public ReadOnlySpan<WorldPoint> CpaPoints => _cpaPoint.AsSpan(0, SlotCount);

    /// <summary>Whether the own ship's CPA point is known
    /// (<see cref="OwnCpaPoints"/>); without it the overlay draws the
    /// target side only.</summary>
    public ReadOnlySpan<bool> HasOwnCpaPoint => _hasOwnCpaPoint.AsSpan(0, SlotCount);

    /// <summary>The own ship's position at the same TCPA where
    /// <see cref="HasOwnCpaPoint"/>.</summary>
    public ReadOnlySpan<WorldPoint> OwnCpaPoints => _ownCpaPoint.AsSpan(0, SlotCount);

    /// <summary>
    /// The changes since the previous call, and a fresh start for the
    /// next window. The spans are valid until the next call.
    /// </summary>
    public AisSceneChanges TakeChanges() => _changes.Take(_trail.AsSpan(0, SlotCount));

    // --- applying -------------------------------------------------------

    private static Derived Derive(AisVesselPayload v)
    {
        var d = new Derived
        {
            Position = Projection.ToWorld(v.Lat, v.Lon),
            Rotation = v.RotationRad ?? double.NaN,
            Opacity = (float)v.Opacity,
        };
        if (TryWorld(v.VectorEndLat, v.VectorEndLon, out d.VectorEnd)) d.HasVector = true;
        if (v.CpaOverlay != AisCpaOverlay.None && TryWorld(v.CpaPointLat, v.CpaPointLon, out d.CpaPoint))
        {
            d.Overlay = v.CpaOverlay;
            d.HasOwnCpaPoint = TryWorld(v.OwnCpaPointLat, v.OwnCpaPointLon, out d.OwnCpaPoint);
        }
        return d;
    }

    private static bool TryWorld(double? lat, double? lon, out WorldPoint point)
    {
        if (lat is double la && lon is double lo)
        {
            point = Projection.ToWorld(la, lo);
            return true;
        }
        point = default;
        return false;
    }

    /// <summary>Removes every vessel a full snapshot does not list.</summary>
    private void RemoveUnlisted(AisVesselPayload[] vessels)
    {
        if (++_stamp == int.MaxValue)
        {
            Array.Clear(_listedStamp);
            _stamp = 1;
        }
        foreach (var v in vessels)
        {
            if (_slotOf.TryGetValue(v.Context, out int listed)) _listedStamp[listed] = _stamp;
        }
        for (int slot = 0; slot < SlotCount; slot++)
        {
            if (_context[slot] is not null && _listedStamp[slot] != _stamp) RemoveSlot(slot);
        }
    }

    private void Add(AisVesselPayload v, in Derived d)
    {
        var identity = v.Static
            ?? throw new ArgumentException($"AIS vessel {v.Context} is new to the chart but came without its identity", nameof(v));
        int slot = _freeCount > 0 ? _free[--_freeCount] : NewSlot();
        _context[slot] = v.Context;
        _generation[slot]++;
        _slotOf.Add(v.Context, slot);
        _static[slot] = identity;
        _payload[slot] = v;
        _position[slot] = d.Position;
        _rotation[slot] = d.Rotation;
        _markerTone[slot] = v.MarkerTone;
        _vectorTone[slot] = v.VectorTone;
        _pulse[slot] = v.Pulse;
        _opacity[slot] = d.Opacity;
        _label[slot] = v.Label;
        _hasVector[slot] = d.HasVector;
        _vectorEnd[slot] = d.VectorEnd;
        _cpaBand[slot] = v.CpaThreat;
        _cpaOverlay[slot] = d.Overlay;
        _cpaPoint[slot] = d.CpaPoint;
        _hasOwnCpaPoint[slot] = d.HasOwnCpaPoint;
        _ownCpaPoint[slot] = d.OwnCpaPoint;
        var trail = _trail[slot] ??= new AisTrail();
        trail.Clear();
        ApplyTrail(trail, v);
        Mark(slot, AisSceneChangeExtensions.Everything, 0);
    }

    private void Update(int slot, AisVesselPayload v, in Derived d)
    {
        var what = AisSceneChange.Payload;
        var previous = _payload[slot]!;

        if (v.Static is { } identity && !ReferenceEquals(identity, _static[slot]))
        {
            var held = _static[slot]!;
            if (identity.ShipColor != held.ShipColor || identity.Beacon != held.Beacon
                || identity.Radar != held.Radar || identity.GlyphCategory != held.GlyphCategory)
                what |= AisSceneChange.Appearance;
            if (identity.DisplayName != held.DisplayName) what |= AisSceneChange.Label;
            if (identity.Title != held.Title) what |= AisSceneChange.Cpa;
            _static[slot] = identity;
        }
        _payload[slot] = v;

        if (_position[slot] != d.Position || !_rotation[slot].Equals(d.Rotation)
            || _hasVector[slot] != d.HasVector || _vectorEnd[slot] != d.VectorEnd)
        {
            what |= AisSceneChange.Position;
            _position[slot] = d.Position;
            _rotation[slot] = d.Rotation;
            _hasVector[slot] = d.HasVector;
            _vectorEnd[slot] = d.VectorEnd;
        }

        if (_markerTone[slot] != v.MarkerTone || _vectorTone[slot] != v.VectorTone
            || _pulse[slot] != v.Pulse || _opacity[slot] != d.Opacity)
        {
            what |= AisSceneChange.Appearance;
            _markerTone[slot] = v.MarkerTone;
            _vectorTone[slot] = v.VectorTone;
            _pulse[slot] = v.Pulse;
            _opacity[slot] = d.Opacity;
        }

        if (_label[slot] != v.Label)
        {
            what |= AisSceneChange.Label;
            _label[slot] = v.Label;
        }

        // The figures only show on a chip, so they count only with an overlay.
        bool chipFigures = (_cpaOverlay[slot] != AisCpaOverlay.None || d.Overlay != AisCpaOverlay.None)
            && (!Nullable.Equals(previous.CpaNm, v.CpaNm) || !Nullable.Equals(previous.TcpaMin, v.TcpaMin));
        if (_cpaBand[slot] != v.CpaThreat || _cpaOverlay[slot] != d.Overlay || _cpaPoint[slot] != d.CpaPoint
            || _hasOwnCpaPoint[slot] != d.HasOwnCpaPoint || _ownCpaPoint[slot] != d.OwnCpaPoint || chipFigures)
        {
            what |= AisSceneChange.Cpa;
            _cpaBand[slot] = v.CpaThreat;
            _cpaOverlay[slot] = d.Overlay;
            _cpaPoint[slot] = d.CpaPoint;
            _hasOwnCpaPoint[slot] = d.HasOwnCpaPoint;
            _ownCpaPoint[slot] = d.OwnCpaPoint;
        }

        long trailFrom = ApplyTrail(_trail[slot]!, v);
        if (trailFrom != long.MaxValue) what |= AisSceneChange.Trail;
        Mark(slot, what, trailFrom);
    }

    /// <summary>Applies an entry's trail fields; returns the number of
    /// the first point that may have changed, the trail's end when only
    /// points were trimmed, or <see cref="long.MaxValue"/> when nothing
    /// changed.</summary>
    private static long ApplyTrail(AisTrail trail, AisVesselPayload v)
    {
        if (v.Trail is { } whole) return trail.Replace(whole) ? 0 : long.MaxValue;
        long end = trail.End;
        int trimmed = trail.TrimHead(v.TrailTrim);
        int appended = v.TrailAppend is { } append ? trail.Append(append) : 0;
        return appended > 0 ? end : trimmed > 0 ? trail.End : long.MaxValue;
    }

    private void RemoveSlot(int slot)
    {
        string context = _context[slot]!;
        _slotOf.Remove(context);
        _context[slot] = null;
        _static[slot] = null;
        _payload[slot] = null;
        _position[slot] = default;
        _rotation[slot] = default;
        _markerTone[slot] = default;
        _vectorTone[slot] = default;
        _pulse[slot] = default;
        _opacity[slot] = default;
        _label[slot] = default;
        _hasVector[slot] = default;
        _vectorEnd[slot] = default;
        _cpaBand[slot] = default;
        _cpaOverlay[slot] = default;
        _cpaPoint[slot] = default;
        _hasOwnCpaPoint[slot] = default;
        _ownCpaPoint[slot] = default;
        _trail[slot]!.Clear();
        _free[_freeCount++] = slot;

        _changes.Removed(slot, context);
        Version++;
    }

    private void Mark(int slot, AisSceneChange what, long trailFrom)
    {
        _changes.Mark(slot, what, trailFrom);
        Version++;
    }

    private int NewSlot()
    {
        int slot = SlotCount;
        if (slot == _context.Length) GrowSlots(Math.Max(InitialSlots, slot * 2));
        SlotCount = slot + 1;
        return slot;
    }

    private void GrowSlots(int capacity)
    {
        Array.Resize(ref _free, capacity);
        Array.Resize(ref _context, capacity);
        Array.Resize(ref _generation, capacity);
        Array.Resize(ref _static, capacity);
        Array.Resize(ref _payload, capacity);
        Array.Resize(ref _position, capacity);
        Array.Resize(ref _rotation, capacity);
        Array.Resize(ref _markerTone, capacity);
        Array.Resize(ref _vectorTone, capacity);
        Array.Resize(ref _pulse, capacity);
        Array.Resize(ref _opacity, capacity);
        Array.Resize(ref _label, capacity);
        Array.Resize(ref _hasVector, capacity);
        Array.Resize(ref _vectorEnd, capacity);
        Array.Resize(ref _cpaBand, capacity);
        Array.Resize(ref _cpaOverlay, capacity);
        Array.Resize(ref _cpaPoint, capacity);
        Array.Resize(ref _hasOwnCpaPoint, capacity);
        Array.Resize(ref _ownCpaPoint, capacity);
        Array.Resize(ref _trail, capacity);
        Array.Resize(ref _listedStamp, capacity);
        _changes.Grow(capacity);
    }

    private int LiveSlot(int slot) =>
        IsLive(slot) ? slot : throw new ArgumentOutOfRangeException(nameof(slot), slot, "the slot holds no vessel");
}
