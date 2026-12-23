using System.Globalization;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Ais;

/// <summary>The candidates an AIS target can offer.</summary>
public enum AisLabelKind : byte
{
    /// <summary>The name to the right of the marker.</summary>
    Name = 0,
    /// <summary>The CPA chip on the closest-approach segment: title,
    /// CPA and TCPA.</summary>
    CpaChip = 1,
    /// <summary>No text: reserves a Distress or Danger marker (a beacon
    /// or a target in the CPA alarm band) whose name is not shown, so no
    /// label covers it.</summary>
    Symbol = 2,
}

/// <summary>Chart-wide state the AIS labels depend on.</summary>
/// <param name="HarborMode">Harbour mode hides every name label but a
/// distress beacon's and an alarmed target's without a chip.</param>
/// <param name="LabelsVisible">The helm's persistent name-label setting;
/// off hides the same names harbour mode hides.</param>
/// <param name="Zoom">Camera zoom (256 px tiles, <see cref="MapCamera.Zoom"/>):
/// the same names need <see cref="AisLabelCandidates.MinLabelZoom"/>, and
/// the chip's placement depends on the segment's length on screen.</param>
/// <param name="OpenWarnChip">Context of the CPA-warning target whose chip
/// the helm opened with a tap, or null. Alarm chips are always open.</param>
public readonly record struct AisLabelView(bool HarborMode, bool LabelsVisible, double Zoom, string? OpenWarnChip = null);

/// <summary>
/// The AIS layer's labels for the placer (<see cref="ILabelSource"/>),
/// built from an <see cref="AisScene"/> with the rules of
/// <c>aisLayer.js</c> <c>renderLabel</c> and <c>renderCpaOverlay</c>:
/// <list type="bullet">
/// <item><b>Name</b>: needs the sender's label visibility and a display
/// name, and passes the chart-wide gates (harbour mode off, the labels
/// setting on, zoom at least <see cref="MinLabelZoom"/>). Two kinds of
/// name skip the gates, because the helm must be able to read them:
/// a distress beacon's (<see cref="AisSymbols.IsBeacon"/>: SART, MOB,
/// EPIRB), which also ignores the sender's visibility and reads as its
/// category when it has no name ("AIS-MOB"); and the name of a target in
/// the CPA alarm band that has no chip on the chart (a plugin alarm with
/// no own fix, an overlay with no own CPA point, a band held past TCPA).
/// The name sits <see cref="NameGapPx"/> right of the marker icon.
/// Priority <see cref="LabelPriority.Distress"/> for a beacon,
/// <see cref="LabelPriority.Danger"/> for the alarm band,
/// <see cref="LabelPriority.Warn"/> for the warning band,
/// otherwise <see cref="LabelPriority.NamedVessel"/>: the band counts,
/// not the overlay.</item>
/// <item><b>CPA chip</b>: for a target with a CPA overlay and an own CPA
/// point (without it there is no segment to carry the chip), centred on
/// the segment between the two CPA points, or just above it while the
/// segment is short on screen (under 70 px, back on the line over 90 px,
/// unchanged in between so a target near a threshold does not flap).
/// An alarm overlay's chip is always a <see cref="LabelPriority.Danger"/>
/// candidate (<see cref="LabelLook.CpaDanger"/>); a warning overlay's is a
/// <see cref="LabelPriority.Warn"/> candidate (<see cref="LabelLook.CpaWarn"/>)
/// only while the helm has it open. The text is the Leaflet chip's: the
/// title on the first line, then <c>"0.12nm  T -9′"</c> (the title alone
/// if the figures are missing). Its anchor is the segment, not the
/// marker, so it carries no symbol.</item>
/// <item><b>Symbol</b>: a beacon or alarm-band target whose name is not
/// shown offers a text-less candidate on its marker (Distress for a
/// beacon, Danger for an alarm), so the placer keeps every label off it.</item>
/// </list>
/// A name candidate carries its marker's size (<see cref="AisSymbols.SymbolPx"/>:
/// the icon, or the pulse ring of an alarmed target). The scene decides
/// nothing about the target and neither does this: visibility, CPA band
/// and beacon category all come from the controller.
///
/// <para><b>Order.</b> Most important first, the placer's tie-break
/// within a priority: beacon names, alarm chips, alarm names, alarm
/// symbols (together the <see cref="DangerCount"/> prefix), warning chips,
/// warning names, other names; within each, the
/// nearest target first (<see cref="AisVesselPayload.RangeNm"/>, unknown
/// range last), then by slot.</para>
///
/// <para><b>Fading.</b> Candidates carry no opacity. The layer fades a
/// placed label with its marker: <see cref="TryResolve"/> gives the slot,
/// and <see cref="AisScene.Opacities"/> its marker's opacity.</para>
///
/// <para><b>Costs.</b> <see cref="Rebuild"/> does nothing when neither the
/// scene (<see cref="AisScene.Version"/>) nor the view changed; otherwise
/// it walks the slots once and sorts the candidates in place. Chip text is
/// formatted only when its title or figures change, so a rebuild after a
/// positions-only delta allocates nothing.</para>
/// </summary>
public sealed class AisLabelCandidates : ILabelSource
{
    /// <summary>Lowest zoom with name labels (<c>AIS_LABEL_MIN_ZOOM</c>):
    /// at harbour-overview scale a label per target is a wall of text.</summary>
    public const double MinLabelZoom = 12;

    /// <summary>Gap between the marker icon's right edge and the name.</summary>
    public const float NameGapPx = 4;

    /// <summary>Segment lengths on screen where the chip moves above the
    /// segment (shorter than <see cref="ChipCompactEnterPx"/>) and back
    /// onto it (longer than <see cref="ChipCompactLeavePx"/>).</summary>
    public const double ChipCompactEnterPx = 70;
    public const double ChipCompactLeavePx = 90;

    /// <summary>How far above the segment a compact chip's bottom edge
    /// sits: Leaflet's tooltip offset (6 px) plus the 6 px margin its
    /// stylesheet gives a top tooltip.</summary>
    public const float ChipCompactLiftPx = 12;

    private const sbyte PlacementUnknown = -1;

    // Importance tiers (see Order in the class summary), lowest first.
    private const int TierBeaconName = 0;
    private const int TierAlarmChip = 1;
    private const int TierAlarmName = 2;
    private const int TierAlarmSymbol = 3;
    private const int TierWarnChip = 4;
    private const int TierWarnName = 5;
    private const int TierName = 6;

    private readonly AisScene _scene;
    private LabelCandidate[] _candidates = [];
    private int _count;

    // This rebuild's candidates and their sort keys, before ordering.
    private LabelCandidate[] _built = [];
    private OrderKey[] _keys = [];

    // Per slot, for the vessel of _stateGeneration[slot]: the chip
    // placement (PlacementUnknown, 0 on the line, 1 above) and the chip
    // text with the inputs it was formatted from.
    private int[] _stateGeneration = [];
    private sbyte[] _compact = [];
    private string?[] _chipText = [];
    private string?[] _chipTitle = [];
    private double[] _chipCpaNm = [];
    private double[] _chipTcpaMin = [];

    // Per slot: whether the vessel is a beacon, its category and what a
    // nameless one reads as, worked out for the identity record
    // _beaconFor[slot] (the classification can allocate, so it runs once
    // per identity).
    private AisVesselStatic?[] _beaconFor = [];
    private bool[] _beacon = [];
    private string?[] _beaconCategory = [];
    private string?[] _beaconText = [];

    private bool _hasBuilt;
    private long _builtSceneVersion;
    private AisLabelView _builtView;

    /// <summary>Sort key: tier, then range, then slot and kind, so no two
    /// candidates tie and the order does not depend on the sort.</summary>
    private readonly record struct OrderKey(int Tier, double RangeNm, int Slot, AisLabelKind Kind) : IComparable<OrderKey>
    {
        public int CompareTo(OrderKey other)
        {
            int c = Tier.CompareTo(other.Tier);
            if (c != 0) return c;
            c = RangeNm.CompareTo(other.RangeNm);
            if (c != 0) return c;
            c = Slot.CompareTo(other.Slot);
            return c != 0 ? c : Kind.CompareTo(other.Kind);
        }
    }

    public AisLabelCandidates(AisScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        _scene = scene;
    }

    /// <inheritdoc/>
    public long LabelVersion { get; private set; }

    /// <inheritdoc/>
    public ReadOnlySpan<LabelCandidate> LabelCandidates => _candidates.AsSpan(0, _count);

    /// <inheritdoc/>
    /// <remarks>The first four tiers (beacon names, alarm chips, alarm names,
    /// alarm symbols) are exactly the Distress and Danger candidates; AIS
    /// offers no protected symbol below them.</remarks>
    public int DangerCount { get; private set; }

    /// <summary>
    /// Rebuilds the candidates for the scene as it stands and
    /// <paramref name="view"/>; run it after the scene changed and when
    /// the camera settles, before the placer.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The zoom is NaN or
    /// infinite.</exception>
    public void Rebuild(in AisLabelView view)
    {
        if (!double.IsFinite(view.Zoom)) throw new ArgumentOutOfRangeException(nameof(view), view.Zoom, "zoom must be finite");
        if (_hasBuilt && _builtSceneVersion == _scene.Version && _builtView == view) return;

        int slots = _scene.SlotCount;
        EnsureSlots(slots);
        bool names = view.LabelsVisible && !view.HarborMode && view.Zoom >= MinLabelZoom;
        double scale = MapCamera.TileSizePx * Math.Pow(2, view.Zoom);
        int openChip = view.OpenWarnChip is { } open && _scene.TryGetSlot(open, out int openSlot) ? openSlot : -1;

        var positions = _scene.Positions;
        var labels = _scene.Labels;
        var pulses = _scene.Pulses;
        var bands = _scene.CpaBands;
        var overlays = _scene.CpaOverlays;
        var hasOwnCpa = _scene.HasOwnCpaPoint;
        var cpaPoints = _scene.CpaPoints;
        var ownCpaPoints = _scene.OwnCpaPoints;

        int n = 0;
        for (int slot = 0; slot < slots; slot++)
        {
            if (!_scene.IsLive(slot)) continue;
            int generation = _scene.Generation(slot);
            if (_stateGeneration[slot] != generation) ResetSlot(slot, generation);

            var identity = _scene.Static(slot);
            var payload = _scene.Payload(slot);
            var band = bands[slot];
            var overlay = overlays[slot];
            bool beacon = Beacon(slot, identity);
            double range = payload.RangeNm is double r && double.IsFinite(r) ? r : double.PositiveInfinity;

            bool chip = false;
            if (overlay == AisCpaOverlay.None || !hasOwnCpa[slot])
            {
                // No segment: the next one places afresh.
                _compact[slot] = PlacementUnknown;
            }
            else
            {
                var own = ownCpaPoints[slot];
                var target = cpaPoints[slot];
                double targetX = Projection.UnwrapNear(target.X, own.X);
                double dx = (targetX - own.X) * scale;
                double dy = (target.Y - own.Y) * scale;
                bool? was = _compact[slot] == PlacementUnknown ? null : _compact[slot] == 1;
                bool compact = ChipCompact(Math.Sqrt(dx * dx + dy * dy), was);
                _compact[slot] = compact ? (sbyte)1 : (sbyte)0;
                bool alarm = overlay == AisCpaOverlay.Alarm;
                if (alarm || slot == openChip)
                {
                    chip = true;
                    var middle = new WorldPoint((own.X + targetX) / 2, (own.Y + target.Y) / 2);
                    Add(ref n, new LabelCandidate(KeyOf(slot, generation, AisLabelKind.CpaChip), middle,
                        0, compact ? -ChipCompactLiftPx : 0, compact ? LabelAlign.Above : LabelAlign.Center,
                        alarm ? LabelPriority.Danger : LabelPriority.Warn, alarm ? LabelLook.CpaDanger : LabelLook.CpaWarn,
                        ChipText(slot, identity, payload), 0),
                        new OrderKey(alarm ? TierAlarmChip : TierWarnChip, range, slot, AisLabelKind.CpaChip));
                }
            }

            bool alarmBand = band == AisCpaBand.Alarm;
            string? text = NameText(identity, beacon ? _beaconText[slot] : null, labels[slot] != AisLabel.Hidden);
            float symbol = AisSymbols.SymbolPx(identity, beacon, pulses[slot]);
            if (text is not null && (names || beacon || labels[slot] == AisLabel.Always || (alarmBand && !chip)))
            {
                var priority = NamePriority(beacon, band);
                int tier = beacon ? TierBeaconName : priority switch
                {
                    LabelPriority.Distress or LabelPriority.Danger => TierAlarmName,
                    LabelPriority.Warn => TierWarnName,
                    _ => TierName,
                };
                Add(ref n, new LabelCandidate(KeyOf(slot, generation, AisLabelKind.Name), positions[slot],
                    AisSymbols.IconPx(identity, beacon) / 2 + NameGapPx, 0, LabelAlign.Right, priority, LabelLook.Name, text, symbol),
                    new OrderKey(tier, range, slot, AisLabelKind.Name));
            }
            // A beacon always has a text (its category at least); it stays in
            // the test so a beacon can never end up with neither.
            else if (beacon || alarmBand)
            {
                Add(ref n, new LabelCandidate(KeyOf(slot, generation, AisLabelKind.Symbol), positions[slot],
                    0, 0, LabelAlign.Center, beacon ? LabelPriority.Distress : LabelPriority.Danger, LabelLook.Name, "", symbol),
                    new OrderKey(TierAlarmSymbol, range, slot, AisLabelKind.Symbol));
            }
        }

        _keys.AsSpan(0, n).Sort(_built.AsSpan(0, n));
        int danger = 0;
        while (danger < n && _keys[danger].Tier <= TierAlarmSymbol) danger++;
        // The prefix follows from the candidates' tiers, so it changes only
        // with them.
        bool changed = n != _count;
        DangerCount = danger;
        if (_candidates.Length < n) Array.Resize(ref _candidates, Math.Max(n, _candidates.Length * 2));
        for (int i = 0; i < n; i++)
        {
            if (i < _count && _candidates[i] == _built[i]) continue;
            _candidates[i] = _built[i];
            changed = true;
        }
        // Drop the text references the shorter list no longer uses.
        if (n < _count) _candidates.AsSpan(n, _count - n).Clear();
        _built.AsSpan(0, n).Clear();
        _count = n;
        if (changed) LabelVersion++;
        _hasBuilt = true;
        _builtSceneVersion = _scene.Version;
        _builtView = view;
    }

    /// <summary>The live slot and candidate kind a key names, or false
    /// when that vessel has left (its slot may hold another).</summary>
    public bool TryResolve(long key, out int slot, out AisLabelKind kind)
    {
        slot = (int)((uint)key >> KindBits);
        kind = (AisLabelKind)(key & KindMask);
        return kind <= AisLabelKind.Symbol && _scene.IsLive(slot) && _scene.Generation(slot) == (int)(key >> 32);
    }

    /// <summary>
    /// Whether the vessel in <paramref name="slot"/> is a distress beacon
    /// (<see cref="AisSymbols.IsBeacon"/>, the test its name label follows),
    /// and its category ("SART", "MOB", "EPIRB", or null when the beacon test
    /// knows none). The marker layer draws a beacon's bullseye from these, so
    /// the label and the marker never disagree. Worked out once per identity
    /// record and shared with <see cref="Rebuild"/>; allocation free after
    /// that.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The slot holds no vessel.</exception>
    public bool IsBeacon(int slot, out string? category)
    {
        var identity = _scene.Static(slot);
        EnsureSlots(_scene.SlotCount);
        int generation = _scene.Generation(slot);
        if (_stateGeneration[slot] != generation) ResetSlot(slot, generation);
        bool beacon = Beacon(slot, identity);
        category = _beaconCategory[slot];
        return beacon;
    }

    /// <summary>
    /// Chip placement with hysteresis, a port of <c>cpaChipCompact</c>:
    /// above the segment (true) under <see cref="ChipCompactEnterPx"/>, on
    /// it over <see cref="ChipCompactLeavePx"/>, the previous placement in
    /// between, and the midpoint split when there is none yet.
    /// Example: (80, true) -> true; (80, false) -> false; (79, null) -> true;
    /// (95, true) -> false.
    /// </summary>
    internal static bool ChipCompact(double lengthPx, bool? wasCompact)
    {
        if (lengthPx < ChipCompactEnterPx) return true;
        if (lengthPx > ChipCompactLeavePx) return false;
        return wasCompact ?? lengthPx < (ChipCompactEnterPx + ChipCompactLeavePx) / 2;
    }

    /// <summary>The name a target shows, or null for none: a beacon's
    /// display name, else its category (<paramref name="beaconText"/>,
    /// "AIS-MOB"), whatever the sender's visibility; any other target's
    /// display name while the sender shows it.</summary>
    private static string? NameText(AisVesselStatic identity, string? beaconText, bool visible)
    {
        string? name = string.IsNullOrEmpty(identity.DisplayName) ? null : identity.DisplayName;
        if (beaconText is not null) return name ?? beaconText;
        return visible ? name : null;
    }

    /// <summary>Whether the slot's vessel is a beacon, classified again only
    /// when its identity record changes.</summary>
    private bool Beacon(int slot, AisVesselStatic identity)
    {
        if (ReferenceEquals(_beaconFor[slot], identity)) return _beacon[slot];
        string context = _scene.Context(slot);
        // The category of the same classification names a nameless beacon
        // and picks its bullseye.
        bool beacon = AisSymbols.IsBeacon(identity, context, out string? category);
        _beaconFor[slot] = identity;
        _beacon[slot] = beacon;
        _beaconCategory[slot] = beacon ? category : null;
        _beaconText[slot] = category is null ? null : AisSymbols.BeaconText(category);
        return beacon;
    }

    /// <summary>The Leaflet chip's two lines, e.g. "Freya\n0.12nm  T -9′",
    /// or the title alone when a figure is missing or not finite;
    /// formatted again only when the title or a figure changes.</summary>
    private string ChipText(int slot, AisVesselStatic identity, AisVesselPayload payload)
    {
        // NaN stands for a missing figure; NaN.Equals(NaN) keeps the cache.
        double cpaNm = payload.CpaNm is double c && double.IsFinite(c) ? c : double.NaN;
        double tcpaMin = payload.TcpaMin is double t && double.IsFinite(t) ? t : double.NaN;
        var text = _chipText[slot];
        if (text is not null && ReferenceEquals(_chipTitle[slot], identity.Title)
            && _chipCpaNm[slot].Equals(cpaNm) && _chipTcpaMin[slot].Equals(tcpaMin))
            return text;
        text = double.IsNaN(cpaNm) || double.IsNaN(tcpaMin)
            ? identity.Title
            : string.Create(CultureInfo.InvariantCulture, $"{identity.Title}\n{cpaNm:F2}nm  T -{tcpaMin:F0}′");
        _chipText[slot] = text;
        _chipTitle[slot] = identity.Title;
        _chipCpaNm[slot] = cpaNm;
        _chipTcpaMin[slot] = tcpaMin;
        return text;
    }

    private void Add(ref int n, in LabelCandidate candidate, OrderKey key)
    {
        if (n == _built.Length)
        {
            int capacity = Math.Max(16, n * 2);
            Array.Resize(ref _built, capacity);
            Array.Resize(ref _keys, capacity);
        }
        _built[n] = candidate;
        _keys[n] = key;
        n++;
    }

    private static LabelPriority NamePriority(bool beacon, AisCpaBand band) =>
        beacon ? LabelPriority.Distress : band switch
        {
            AisCpaBand.Alarm => LabelPriority.Danger,
            AisCpaBand.Warn => LabelPriority.Warn,
            AisCpaBand.None => LabelPriority.NamedVessel,
            _ => throw new ArgumentOutOfRangeException(nameof(band), band, null),
        };

    // Key: the slot's generation in the high 32 bits, then the slot and the
    // kind, so a key never names the next vessel to take the slot.
    private const int KindBits = 2;
    private const long KindMask = (1 << KindBits) - 1;

    private static long KeyOf(int slot, int generation, AisLabelKind kind) =>
        ((long)generation << 32) | (uint)((slot << KindBits) | (int)kind);

    private void ResetSlot(int slot, int generation)
    {
        _stateGeneration[slot] = generation;
        _compact[slot] = PlacementUnknown;
        _chipText[slot] = null;
        _chipTitle[slot] = null;
        _beaconFor[slot] = null;
    }

    private void EnsureSlots(int slots)
    {
        if (_stateGeneration.Length >= slots) return;
        int capacity = Math.Max(slots, _stateGeneration.Length * 2);
        // Generation 0 is never live (a vessel's first slot use makes it
        // 1), so a grown slot resets on first sight.
        Array.Resize(ref _stateGeneration, capacity);
        Array.Resize(ref _compact, capacity);
        Array.Resize(ref _chipText, capacity);
        Array.Resize(ref _chipTitle, capacity);
        Array.Resize(ref _chipCpaNm, capacity);
        Array.Resize(ref _chipTcpaMin, capacity);
        Array.Resize(ref _beaconFor, capacity);
        Array.Resize(ref _beacon, capacity);
        Array.Resize(ref _beaconCategory, capacity);
        Array.Resize(ref _beaconText, capacity);
    }
}
