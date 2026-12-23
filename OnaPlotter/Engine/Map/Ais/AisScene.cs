using System.Globalization;
using Microsoft.Extensions.Logging;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Ais;

/// <summary>What <see cref="AisScene.Apply"/> did with an update.</summary>
public enum AisUpdateResult
{
    /// <summary>Applied; the scene holds the update's sequence.</summary>
    Accepted,
    /// <summary>Refused: a delta whose base is not the sequence the scene
    /// holds (the scene was rebuilt, or a push was lost). The normal
    /// answer is a full snapshot.</summary>
    StaleBase,
    /// <summary>Refused: a vessel the scene does not hold arrived without
    /// its identity block, so sender and scene disagree on what is held.
    /// A full snapshot repairs it, but it should not happen.</summary>
    UnknownVessel,
}

/// <summary>
/// The AIS picture of Engine A as plain data: every vessel the chart
/// draws, as <see cref="AisLayerController"/> shaped it, in world units
/// and laid out struct-of-arrays so a layer packs sprites, lines and
/// labels straight from spans. It renders nothing and decides nothing:
/// classification, colour roles, opacity, label visibility and the CPA
/// band all arrive on the payload; the scene only applies them.
///
/// <para><b>Protocol.</b> <see cref="Apply"/> takes the same
/// <see cref="AisUpdatePayload"/> stream as <c>aisLayer.js</c>
/// <c>updateAisTargets</c>, with the same acceptance:
/// <list type="bullet">
/// <item>a full snapshot (<c>baseSeq = -1</c>) is always accepted, and
/// drops every vessel it does not list;</item>
/// <item>a delta is accepted only on the sequence held
/// (<see cref="HeldSeq"/>), so after a refusal only a full snapshot is
/// accepted;</item>
/// <item>an update is refused when an entry without
/// <see cref="AisVesselPayload.Static"/> names a vessel the scene does
/// not hold at that point: not held, or removed by the same update, and
/// not created by an earlier entry of it;</item>
/// <item>removals apply before the vessels; an entry replaces the
/// vessel's whole dynamic state (a null field means absent, not
/// unchanged), and a missing <c>Static</c> keeps the identity held;</item>
/// <item>trails follow <c>applyTrailUpdate</c>: a whole <c>Trail</c>
/// replaces the held one, otherwise <c>TrailTrim</c> points (clamped to
/// what is held) drop from the head and <c>TrailAppend</c> is appended;
/// a trailing odd wire element is ignored.</item>
/// </list>
/// One thing is stricter than the Leaflet renderer: an update is checked
/// whole before anything is written, so a refused or malformed update
/// leaves the picture exactly as it was rather than half applied.
/// Either way the next accepted update is a full snapshot. Refusing an
/// update the renderer could apply (Leaflet's mid-drag deferral on a slow
/// client) is the layer's call: it answers false without applying.</para>
///
/// <para><b>Malformed entries.</b> One bad vessel never freezes the
/// picture. An entry that cannot be applied (a null entry or context, an
/// enum value outside its type, an unknown CPA band, a non-finite
/// position or trail point) is skipped on its own: a vessel the scene
/// holds keeps its last good state (a full snapshot does not drop it), a
/// new one stays out, and the rest of the update applies, so the picture
/// still moves. A null removed context is skipped the same way. The
/// sender counts an accepted update as delivered and sends only changes
/// after it, so whatever a skipped entry carried (a vessel's first
/// identity, trail points appended or trimmed, a removal) would be lost
/// for good: an update with a skipped entry is applied but its sequence is
/// not held (<see cref="HeldSeq"/> is <see cref="NoSequence"/>), so the
/// next delta is refused and the sender answers with a full snapshot.
/// Skipped entries count in <see cref="MalformedEntries"/> and are logged
/// as a warning at most once a minute. A vessel whose entries stay
/// malformed is skipped in every snapshot too; an update refused because
/// a later entry names a vessel an earlier, skipped entry would have
/// created counts that entry as well. Only an update without its arrays
/// throws <see cref="ArgumentException"/>; it changes nothing and drops
/// the held sequence. A drawing extra the scene cannot use is left out
/// for that vessel alone: a non-finite rotation draws the marker
/// unrotated, a non-finite vector end draws no vector, an opacity that is
/// not a number in 0..1 draws it opaque, an overlay without a finite CPA
/// point draws no overlay (the band stays), and a non-finite own CPA
/// point draws the target side only.</para>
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

    /// <summary>Least time between two malformed-entry warnings.</summary>
    internal static readonly TimeSpan MalformedLogInterval = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time;
    private readonly ILogger _logger;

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
    private AisCpaBand[] _cpaBand = [];
    private AisCpaOverlay[] _cpaOverlay = [];
    private WorldPoint[] _cpaPoint = [];
    private bool[] _hasOwnCpaPoint = [];
    private WorldPoint[] _ownCpaPoint = [];
    private AisTrail?[] _trail = [];

    private readonly AisSceneChangeLog _changes = new();

    // Apply scratch: derived values per update entry, and the stamp that
    // marks the slots a full snapshot lists.
    private Prepared[] _prepared = [];
    private int[] _listedStamp = [];
    private int _stamp;

    // Malformed entries skipped since the last warning, the first one's
    // context and defect, and when the last warning went out.
    private long _unreported;
    // Entries skipped by the update being committed.
    private int _skipped;
    private string? _firstContext;
    private EntryDefect _firstDefect;
    private DateTimeOffset? _lastWarning;

    /// <summary>Why an entry was skipped.</summary>
    private enum EntryDefect : byte
    {
        None,
        NullEntry,
        NullContext,
        NullRemoval,
        UndefinedEnum,
        UnknownBand,
        Position,
        TrailPoint,
    }

    /// <param name="time">The clock of <see cref="LastAcceptedUtc"/> and of
    /// the malformed-entry warnings.</param>
    /// <param name="logger">Where skipped entries are reported (the
    /// layer's logger).</param>
    public AisScene(TimeProvider time, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _time = time;
        _logger = logger;
    }

    /// <summary>Values of one update entry derived and checked before
    /// anything is written.</summary>
    private struct Prepared
    {
        public WorldPoint Position;
        public double Rotation;
        public float Opacity;
        public AisCpaBand Band;
        public AisCpaOverlay Overlay;
        public bool HasVector;
        public WorldPoint VectorEnd;
        public WorldPoint CpaPoint;
        public bool HasOwnCpaPoint;
        public WorldPoint OwnCpaPoint;
        /// <summary>The entry is skipped, for this reason.</summary>
        public EntryDefect Defect;
    }

    /// <summary>Sequence of the last accepted update, or
    /// <see cref="NoSequence"/> before the first and after a refusal.</summary>
    public int HeldSeq { get; private set; } = NoSequence;

    /// <summary>The sender's clock (<see cref="AisUpdatePayload.NowUtc"/>)
    /// as of the last accepted update, for "N min ago" readings that
    /// must not depend on the browser clock.</summary>
    public string? NowUtc { get; private set; }

    /// <summary>The time of the last accepted update (by the injected
    /// clock), or null before the first. It cannot tell staleness on its
    /// own: the controller sends nothing while nothing changed, so a quiet
    /// harbour and a dead link look alike here, and a stale-AIS warning
    /// needs the sender's heartbeat as well.</summary>
    public DateTimeOffset? LastAcceptedUtc { get; private set; }

    /// <summary>Entries and removed contexts skipped as malformed since the
    /// scene was made, plus refusals a skipped entry caused (see the class
    /// summary). A sender in good health keeps it at 0.</summary>
    public long MalformedEntries { get; private set; }

    /// <summary>Changes whenever any vessel is added, removed or changed.</summary>
    public long Version { get; private set; }

    /// <summary>Vessels held.</summary>
    public int Count => _slotOf.Count;

    /// <summary>Length of every per-slot span: one past the highest slot
    /// ever used.</summary>
    public int SlotCount { get; private set; }

    /// <summary>Applies an update if the scene can; see the protocol in
    /// the class summary.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="update"/> is null.</exception>
    /// <exception cref="ArgumentException">The update has no vessel or
    /// removed array; nothing was applied and <see cref="HeldSeq"/> is
    /// <see cref="NoSequence"/>.</exception>
    public AisUpdateResult Apply(AisUpdatePayload update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!update.IsFull && update.BaseSeq != HeldSeq)
        {
            HeldSeq = NoSequence;
            return AisUpdateResult.StaleBase;
        }

        AisUpdateResult result;
        try
        {
            result = Check(update);
        }
        catch (ArgumentException)
        {
            // What the sender believes is drawn is now unknown: accept
            // only a full snapshot next. Nothing was written.
            HeldSeq = NoSequence;
            throw;
        }
        if (result != AisUpdateResult.Accepted)
        {
            HeldSeq = NoSequence;
            return result;
        }
        _skipped = 0;
        Commit(update);
        // A skipped entry's data is lost to a delta stream: refuse the next
        // delta so the sender resends everything (see the class summary).
        HeldSeq = _skipped > 0 ? NoSequence : update.Seq;
        NowUtc = update.NowUtc;
        LastAcceptedUtc = _time.GetUtcNow();
        if (_unreported > 0) ReportMalformed(update.Seq);
        return AisUpdateResult.Accepted;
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
    public ReadOnlySpan<AisCpaBand> CpaBands => _cpaBand.AsSpan(0, SlotCount);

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

    // --- checking -------------------------------------------------------

    /// <summary>Checks the whole update before anything is written:
    /// refuses an unknown vessel without identity, throws on an update
    /// without its arrays, marks the malformed entries to skip, and fills
    /// <see cref="_prepared"/>. Skipped entries are counted only once the
    /// update is accepted.</summary>
    private AisUpdateResult Check(AisUpdatePayload update)
    {
        var vessels = update.Vessels;
        var removed = update.Removed;
        if (vessels is null || removed is null)
            throw new ArgumentException($"Malformed AIS update: {(vessels is null ? "vessels" : "removed")} is null", nameof(update));

        Ensure(ref _prepared, vessels.Length);
        for (int i = 0; i < vessels.Length; i++)
        {
            var v = vessels[i];
            if (v is null || v.Context is null)
            {
                _prepared[i] = new Prepared { Defect = v is null ? EntryDefect.NullEntry : EntryDefect.NullContext };
                continue;
            }
            if (v.Static is null && !IsKnownAt(vessels, i, removed))
            {
                CountSkippedCreator(vessels, i);
                return AisUpdateResult.UnknownVessel;
            }
            _prepared[i] = Prepare(v);
        }
        return AisUpdateResult.Accepted;
    }

    /// <summary>Whether entry <paramref name="index"/>'s vessel is held
    /// when the renderer reaches it: held and not removed by this
    /// update, or created by an earlier entry of it that is not skipped.</summary>
    private bool IsKnownAt(AisVesselPayload[] vessels, int index, string[] removed)
    {
        string context = vessels[index].Context;
        if (_slotOf.ContainsKey(context) && Array.IndexOf(removed, context) < 0) return true;
        for (int j = 0; j < index; j++)
        {
            if (_prepared[j].Defect == EntryDefect.None
                && string.Equals(vessels[j].Context, context, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>Counts the skipped earlier entry that would have created
    /// entry <paramref name="index"/>'s vessel, if there is one: the
    /// refusal is that malformed entry's doing.</summary>
    private void CountSkippedCreator(AisVesselPayload[] vessels, int index)
    {
        string context = vessels[index].Context;
        for (int j = 0; j < index; j++)
        {
            if (_prepared[j].Defect is not (EntryDefect.None or EntryDefect.NullEntry or EntryDefect.NullContext)
                && string.Equals(vessels[j].Context, context, StringComparison.Ordinal))
            {
                NoteMalformed(context, _prepared[j].Defect);
                return;
            }
        }
    }

    private static Prepared Prepare(AisVesselPayload v)
    {
        if (!IsDefined(v.MarkerTone) || !IsDefined(v.VectorTone) || !IsDefined(v.CpaOverlay))
            return new Prepared { Defect = EntryDefect.UndefinedEnum };
        if (!AisCpaBandWire.TryParse(v.CpaThreat, out var band)) return new Prepared { Defect = EntryDefect.UnknownBand };
        if (!double.IsFinite(v.Lat) || !double.IsFinite(v.Lon)) return new Prepared { Defect = EntryDefect.Position };
        // Only the trail data the renderer would apply: a whole trail
        // makes the append and trim moot.
        if ((v.Trail ?? v.TrailAppend) is { } trail && !AllFinite(trail)) return new Prepared { Defect = EntryDefect.TrailPoint };

        var p = new Prepared
        {
            Position = Projection.ToWorld(v.Lat, v.Lon),
            Rotation = v.RotationRad is double r && double.IsFinite(r) ? r : double.NaN,
            Opacity = Opacity(v.Opacity),
            Band = band,
        };
        // Both ends or no vector, as the renderer draws it.
        if (TryWorld(v.VectorEndLat, v.VectorEndLon, out var vectorEnd))
        {
            p.HasVector = true;
            p.VectorEnd = vectorEnd;
        }
        if (v.CpaOverlay != AisCpaOverlay.None && TryWorld(v.CpaPointLat, v.CpaPointLon, out var cpaPoint))
        {
            p.Overlay = v.CpaOverlay;
            p.CpaPoint = cpaPoint;
            if (TryWorld(v.OwnCpaPointLat, v.OwnCpaPointLon, out var ownCpaPoint))
            {
                p.HasOwnCpaPoint = true;
                p.OwnCpaPoint = ownCpaPoint;
            }
        }
        return p;
    }

    // Range checks rather than Enum.IsDefined, which runs for every entry
    // of every push: no reflection and no allocation. Enum.IsDefined can
    // allocate: it re-creates the enum's cached metadata when another
    // caller replaced it (248 bytes a call, seen beside other tests). Both
    // enums run from 0 without gaps; AisSceneTests pins these against
    // Enum.IsDefined.
    internal static bool IsDefined(AisTone tone) => (uint)tone <= (uint)AisTone.Radar;

    internal static bool IsDefined(AisCpaOverlay overlay) => (uint)overlay <= (uint)AisCpaOverlay.Warn;

    /// <summary>The point when both coordinates are there and finite.</summary>
    private static bool TryWorld(double? lat, double? lon, out WorldPoint point)
    {
        if (lat is double la && lon is double lo && double.IsFinite(la) && double.IsFinite(lo))
        {
            point = Projection.ToWorld(la, lo);
            return true;
        }
        point = default;
        return false;
    }

    // The wire text is StalenessOpacity's two-decimal value, e.g. "0.55"
    // -> 0.55f; null means fresh, and text that is not a number in 0..1
    // draws opaque rather than hide a target.
    private static float Opacity(string? text) =>
        text is not null && float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float opacity)
            && opacity >= 0f && opacity <= 1f
            ? opacity
            : 1f;

    // A trailing odd element is never read, so it is not checked either.
    private static bool AllFinite(double[] latLon)
    {
        int even = latLon.Length & ~1;
        for (int i = 0; i < even; i++)
        {
            if (!double.IsFinite(latLon[i])) return false;
        }
        return true;
    }

    /// <summary>Counts a skipped entry; the warning goes out once the
    /// update is accepted.</summary>
    private void NoteMalformed(string? context, EntryDefect defect)
    {
        if (_unreported++ == 0)
        {
            _firstContext = context;
            _firstDefect = defect;
        }
        MalformedEntries++;
        _skipped++;
    }

    private void ReportMalformed(int seq)
    {
        var now = _time.GetUtcNow();
        if (_lastWarning is { } last && now - last < MalformedLogInterval) return;
        _lastWarning = now;
        _logger.LogWarning(
            "AIS update {Seq}: skipped {Count} malformed entries since the last report; the first was {Context}: {Defect}",
            seq, _unreported, _firstContext ?? "(no context)", _firstDefect);
        _unreported = 0;
        _firstContext = null;
    }

    // --- committing -----------------------------------------------------

    private void Commit(AisUpdatePayload update)
    {
        var vessels = update.Vessels;
        if (update.IsFull)
        {
            // Anything a full snapshot does not list is gone.
            if (++_stamp == int.MaxValue)
            {
                Array.Clear(_listedStamp);
                _stamp = 1;
            }
            // A skipped entry still lists its vessel: it keeps its last good state.
            foreach (var v in vessels)
            {
                if (v?.Context is { } context && _slotOf.TryGetValue(context, out int listed)) _listedStamp[listed] = _stamp;
            }
            for (int slot = 0; slot < SlotCount; slot++)
            {
                if (_context[slot] is not null && _listedStamp[slot] != _stamp) RemoveSlot(slot);
            }
        }
        foreach (var context in update.Removed)
        {
            if (context is null) NoteMalformed(null, EntryDefect.NullRemoval);
            else if (_slotOf.TryGetValue(context, out int slot)) RemoveSlot(slot);
        }
        for (int i = 0; i < vessels.Length; i++)
        {
            var v = vessels[i];
            ref readonly var p = ref _prepared[i];
            if (p.Defect != EntryDefect.None) NoteMalformed(v?.Context, p.Defect);
            else if (_slotOf.TryGetValue(v.Context, out int slot)) Update(slot, v, in p);
            else Add(v, in p);
        }
    }

    private void Add(AisVesselPayload v, in Prepared p)
    {
        int slot = _freeCount > 0 ? _free[--_freeCount] : NewSlot();
        _context[slot] = v.Context;
        _generation[slot]++;
        _slotOf.Add(v.Context, slot);
        // Check guarantees the identity of a vessel not yet held.
        _static[slot] = v.Static!;
        _payload[slot] = v;
        _position[slot] = p.Position;
        _rotation[slot] = p.Rotation;
        _markerTone[slot] = v.MarkerTone;
        _vectorTone[slot] = v.VectorTone;
        _pulse[slot] = v.Pulse;
        _opacity[slot] = p.Opacity;
        _label[slot] = v.Label;
        _hasVector[slot] = p.HasVector;
        _vectorEnd[slot] = p.VectorEnd;
        _cpaBand[slot] = p.Band;
        _cpaOverlay[slot] = p.Overlay;
        _cpaPoint[slot] = p.CpaPoint;
        _hasOwnCpaPoint[slot] = p.HasOwnCpaPoint;
        _ownCpaPoint[slot] = p.OwnCpaPoint;
        var trail = _trail[slot] ??= new AisTrail();
        trail.Clear();
        ApplyTrail(trail, v);
        Mark(slot, AisSceneChangeExtensions.Everything, 0);
    }

    private void Update(int slot, AisVesselPayload v, in Prepared p)
    {
        var what = AisSceneChange.Payload;
        var previous = _payload[slot]!;

        if (v.Static is { } identity && !ReferenceEquals(identity, _static[slot]))
        {
            var held = _static[slot]!;
            // The MMSI decides whether the marker is a beacon bullseye.
            if (identity.ShipColor != held.ShipColor || identity.SartCategory != held.SartCategory || identity.Mmsi != held.Mmsi
                || identity.Radar != held.Radar || identity.GlyphCategory != held.GlyphCategory)
                what |= AisSceneChange.Appearance;
            if (identity.DisplayName != held.DisplayName) what |= AisSceneChange.Label;
            if (identity.Title != held.Title) what |= AisSceneChange.Cpa;
            _static[slot] = identity;
        }
        _payload[slot] = v;

        if (_position[slot] != p.Position || !_rotation[slot].Equals(p.Rotation)
            || _hasVector[slot] != p.HasVector || _vectorEnd[slot] != p.VectorEnd)
        {
            what |= AisSceneChange.Position;
            _position[slot] = p.Position;
            _rotation[slot] = p.Rotation;
            _hasVector[slot] = p.HasVector;
            _vectorEnd[slot] = p.VectorEnd;
        }

        if (_markerTone[slot] != v.MarkerTone || _vectorTone[slot] != v.VectorTone
            || _pulse[slot] != v.Pulse || _opacity[slot] != p.Opacity)
        {
            what |= AisSceneChange.Appearance;
            _markerTone[slot] = v.MarkerTone;
            _vectorTone[slot] = v.VectorTone;
            _pulse[slot] = v.Pulse;
            _opacity[slot] = p.Opacity;
        }

        if (_label[slot] != v.Label)
        {
            what |= AisSceneChange.Label;
            _label[slot] = v.Label;
        }

        // The figures only show on a chip, so they count only with an overlay.
        bool chipFigures = (_cpaOverlay[slot] != AisCpaOverlay.None || p.Overlay != AisCpaOverlay.None)
            && (!Nullable.Equals(previous.CpaNm, v.CpaNm) || !Nullable.Equals(previous.TcpaMin, v.TcpaMin));
        if (_cpaBand[slot] != p.Band || _cpaOverlay[slot] != p.Overlay || _cpaPoint[slot] != p.CpaPoint
            || _hasOwnCpaPoint[slot] != p.HasOwnCpaPoint || _ownCpaPoint[slot] != p.OwnCpaPoint || chipFigures)
        {
            what |= AisSceneChange.Cpa;
            _cpaBand[slot] = p.Band;
            _cpaOverlay[slot] = p.Overlay;
            _cpaPoint[slot] = p.CpaPoint;
            _hasOwnCpaPoint[slot] = p.HasOwnCpaPoint;
            _ownCpaPoint[slot] = p.OwnCpaPoint;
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

    /// <summary>Makes a scratch array at least <paramref name="length"/>
    /// long; its content is not kept.</summary>
    private static void Ensure<T>(ref T[] array, int length)
    {
        if (array.Length < length) array = new T[Math.Max(length, array.Length * 2)];
    }
}
