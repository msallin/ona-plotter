using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Pushes what changed of the AIS targets in an <see cref="AisStore"/> to
/// <see cref="IAisLayer"/>. Every presentation decision is taken on this side,
/// so the chart only draws them:
/// <list type="bullet">
/// <item><description>Threat band, CPA and COLREGS duty
/// (<see cref="TargetThreats"/>), as the vessel list and the banner have
/// them.</description></item>
/// <item><description>What a target looks like and what its popup says
/// (<see cref="AisPayloadBuilder"/>).</description></item>
/// <item><description>Harbor-mode + position filter via
/// <c>HarborAisFilter.Apply</c>.</description></item>
/// </list>
///
/// <para>Wire protocol: the first push (and any push after a failure or
/// a renderer that lost its state) is a full snapshot. After that each
/// push is a versioned delta with only the vessels whose rendered state
/// changed, identity fields only when they changed, trail points
/// appended / trimmed since the last push, and removed contexts. See
/// <see cref="AisUpdatePayload"/>.</para>
///
/// Lifecycle: instantiated by Map.razor once the chart engine has
/// opened. The page calls <see cref="Push"/> on a 3 s timer;
/// tests drive it directly.
///
/// Threading: Blazor WASM is single-threaded; assumes every call runs on
/// the renderer's synchronisation context.
/// </summary>
public sealed class AisLayerController
{
    private readonly IMapLayerSource _map;
    private readonly AisStore _aisStore;
    private readonly IMooredVesselTracker _mooredTracker;
    private readonly TargetThreats _threats;
    private readonly IUnitPreferences _units;
    private readonly IAppSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<AisLayerController> _logger;
    private readonly AisTrailBuffer _trailBuffer = new();

    /// <summary>What the renderer holds per context, as of the last
    /// accepted push. Diffed against each new build.</summary>
    private Dictionary<string, SentVessel> _sent = new(StringComparer.Ordinal);

    /// <param name="Payload">Last sent dynamic state (Static and trail
    /// fields cleared so record equality compares only the rest).</param>
    /// <param name="Static">Last sent identity fields.</param>
    /// <param name="StaticKey">Inputs <paramref name="Static"/> was built
    /// from; lets an unchanged vessel skip rebuilding its strings.</param>
    internal sealed record SentVessel(AisVesselPayload Payload, AisVesselStatic Static, AisPayloadBuilder.StaticKey StaticKey);

    /// <summary>The other half of the <see cref="_sent"/> double buffer:
    /// each tick fills this and swaps it in on acceptance, so a push
    /// doesn't allocate a fresh dictionary per tick.</summary>
    private Dictionary<string, SentVessel> _spare = new(StringComparer.Ordinal);

    /// <summary>The most recently completed build: <see cref="_sent"/>
    /// once accepted, or <see cref="_spare"/> while the renderer refused
    /// it. Never a dictionary that is being filled.</summary>
    private Dictionary<string, SentVessel> _latest;
    /// <summary>When <see cref="_latest"/> was built; null before the first
    /// build.</summary>
    private DateTime? _latestBuiltAtUtc;

    /// <summary>The vessels of the push being built; kept so its backing
    /// array is grown once.</summary>
    private readonly List<AisVesselPayload> _changed = [];

    private int _seq;
    /// <summary>True until the renderer has accepted a full snapshot, and
    /// again after any failed or refused push.</summary>
    private bool _needsFull = true;

    /// <summary>Everything a build reads besides the time.</summary>
    /// <param name="Shown">The popups' T / M and offset: a preference flip or
    /// the first variation changes their text.</param>
    private readonly record struct PushInputs(
        int StoreVersion,
        double? OwnLat, double? OwnLon, bool OwnFixStale, double? OwnCog, double? OwnSog,
        TargetThreats.Inputs Threats,
        double InactiveMinutes, double CogVectorMinutes,
        ShownReference Shown, UnitSystem Units);

    /// <summary>Of the last accepted push: while they are the same, and
    /// <see cref="MaxSkipInterval"/> hasn't elapsed, nothing is built.</summary>
    private PushInputs _lastInputs;
    private DateTime _lastPushedAtUtc = DateTime.MinValue;

    /// <summary>Maximum quiet window before the skip optimisation gives
    /// up and rebuilds anyway, so time-driven state (moored-vessel dwell
    /// expiry, staleness fade, dead-reckoned CPA) still surfaces.</summary>
    internal static readonly TimeSpan MaxSkipInterval = TimeSpan.FromSeconds(5);

    public AisLayerController(
        IMapLayerSource map,
        AisStore aisStore,
        IMooredVesselTracker mooredTracker,
        TargetThreats threats,
        IAppSettings settings,
        IUnitPreferences units,
        TimeProvider time,
        ILogger<AisLayerController> logger)
    {
        _map = map ?? throw new ArgumentNullException(nameof(map));
        _aisStore = aisStore ?? throw new ArgumentNullException(nameof(aisStore));
        _mooredTracker = mooredTracker ?? throw new ArgumentNullException(nameof(mooredTracker));
        _threats = threats ?? throw new ArgumentNullException(nameof(threats));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _units = units ?? throw new ArgumentNullException(nameof(units));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _latest = _sent;
    }

    /// <summary>
    /// Every target of the latest build, as the chart chip shows it
    /// (position, rotation, colour role, CPA band), whether or not the
    /// renderer accepted the push: the relative-plot fallback that stands
    /// in for a chart engine that cannot draw must still follow the boats.
    /// Empty before the first push. Enumerate it synchronously: the next
    /// push refills the dictionary it reads.
    /// </summary>
    public LatestTargetsView LatestTargets => new(_latest, _latestBuiltAtUtc);

    /// <summary>One target of <see cref="LatestTargets"/>: its dynamic
    /// state (trail fields unset) and its identity fields.</summary>
    public readonly record struct LatestTarget(AisVesselPayload Payload, AisVesselStatic Static);

    /// <summary>Allocation-free view over the latest build; see
    /// <see cref="LatestTargets"/>.</summary>
    public readonly struct LatestTargetsView
    {
        private readonly Dictionary<string, SentVessel> _map;

        internal LatestTargetsView(Dictionary<string, SentVessel> map, DateTime? builtAtUtc)
        {
            _map = map;
            BuiltAtUtc = builtAtUtc;
        }

        public int Count => _map.Count;

        /// <summary>The instant of the build, null before the first. Builds
        /// run on every AIS tick that changed something and at least every
        /// <see cref="MaxSkipInterval"/>; an older one means pushes stopped
        /// (the page's timer gone).</summary>
        public DateTime? BuiltAtUtc { get; }

        public Enumerator GetEnumerator() => new(_map.Values.GetEnumerator());

        public struct Enumerator
        {
            private Dictionary<string, SentVessel>.ValueCollection.Enumerator _inner;

            internal Enumerator(Dictionary<string, SentVessel>.ValueCollection.Enumerator inner) => _inner = inner;

            public readonly LatestTarget Current => new(_inner.Current.Payload, _inner.Current.Static);

            public bool MoveNext() => _inner.MoveNext();
        }
    }

    /// <summary>
    /// Builds and pushes the current AIS state. A failed push is
    /// caught and logged so a hot-path bug doesn't take down the Blazor
    /// render pass; the next tick resends a full snapshot.
    /// </summary>
    public void Push(NavigationData ownship)
    {
        if (ownship is null) return;
        var inputs = InputsOf(ownship);
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        if (!_needsFull && inputs == _lastInputs
            && (nowUtc - _lastPushedAtUtc).Duration() < MaxSkipInterval)
        {
            return;
        }

        try
        {
            bool accepted = BuildAndSend(ownship, nowUtc, full: _needsFull);
            if (!accepted && !_needsFull)
            {
                // The chart does not hold the base this delta applies to (it
                // was rebuilt). Answer with a full snapshot straight away.
                accepted = BuildAndSend(ownship, nowUtc, full: true);
            }
            _needsFull = !accepted;
            if (!accepted) return;

            _lastInputs = inputs;
            _lastPushedAtUtc = nowUtc;
        }
        catch (Exception ex)
        {
            // Topmost handler for a per-tick push: a failure in
            // the renderer must not reach Blazor's error UI and empty
            // the chart. What the renderer holds is now unknown, so the
            // next tick resends everything.
            _needsFull = true;
            _logger.LogWarning(ex, "[ais] the targets were not drawn; the next tick sends them all");
        }
    }

    private PushInputs InputsOf(NavigationData own) => new(
        _aisStore.Version,
        own.Latitude, own.Longitude, own.IsPositionStale, own.CourseOverGroundTrueResolved, own.SpeedOverGroundLastKnown,
        _threats.InputsOf(own, _settings),
        _settings.AisInactiveMinutes, _settings.AisCogVectorMinutes,
        own.ShownReference, _units.Current);

    /// <summary>Builds this tick's state, diffs it against
    /// <see cref="_sent"/> (unless <paramref name="full"/>), and sends.
    /// Returns whether the renderer accepted it; on acceptance
    /// <see cref="_sent"/> becomes the new state.</summary>
    private bool BuildAndSend(NavigationData ownship, DateTime nowUtc, bool full)
    {
        var threats = _threats.Begin(ownship, _settings, nowUtc);
        var tick = AisPayloadBuilder.Tick.Of(ownship, threats.Own, _settings, _units.Current, nowUtc);
        var all = _aisStore.GetVessels();
        _threats.Cleanup(all);
        // Harbor mode hides moored boats, but never a distress beacon
        // (HarborAisFilter keeps those) nor one a server plugin is alarming on:
        // the banner would sound for a hull not drawn. (The local CPA rule
        // raises nothing in Harbor mode.)
        var visible = HarborAisFilter.Apply(all, _mooredTracker, _settings.HarborMode, nowUtc,
            threats.HasServerAlarm);

        var next = _spare;
        // A refused build is the latest until this one completes; never
        // let a reader see the dictionary half filled.
        if (ReferenceEquals(_latest, next)) _latest = _sent;
        next.Clear();
        _changed.Clear();
        foreach (var v in visible)
        {
            if (!TryGuardFiniteInputs(v, out double vLat, out double vLon))
            {
                LogSkippedFiniteCheck(v, nowUtc);
                continue;
            }
            // Duplicate contexts can't reach the wire twice.
            if (next.ContainsKey(v.Context)) continue;
            try
            {
                var threat = threats.Judge(v);
                _sent.TryGetValue(v.Context, out var prev);
                var (vessel, send) = Diff(v, vLat, vLon, in threat, in tick, prev, full);
                next[v.Context] = vessel;
                if (send is not null) _changed.Add(send);
            }
            catch (Exception ex)
            {
                // Per-vessel firewall: a corrupt record or math edge case
                // must not poison the rest of the snapshot. Includes the
                // inputs so a recurring offender is reconstructable.
                _logger.LogWarning(ex, "[ais] {Context} not drawn (lat={Lat} lon={Lon} cog={Cog} sog={Sog})",
                    v.Context, v.Latitude, v.Longitude, v.CourseOverGround, v.SpeedOverGround);
            }
        }
        _trailBuffer.EndSweep();
        _latest = next;
        _latestBuiltAtUtc = nowUtc;
        return Send(next, full);
    }

    /// <summary>Sends <see cref="_changed"/> and what is gone from
    /// <paramref name="next"/>; nothing when neither has any.</summary>
    private bool Send(Dictionary<string, SentVessel> next, bool full)
    {
        string[] removed = full ? [] : RemovedContexts(_sent, next);

        if (!full && _changed.Count == 0 && removed.Length == 0)
        {
            SwapSent(next);
            return true;
        }

        int seq = _seq + 1;
        var update = new AisUpdatePayload(
            Seq: seq,
            BaseSeq: full ? AisUpdatePayload.FullSnapshot : _seq,
            Vessels: _changed.ToArray(),
            Removed: removed);
        bool accepted = _map.Layers.Ais.UpdateAisTargets(update);
        if (accepted)
        {
            _seq = seq;
            SwapSent(next);
        }
        return accepted;
    }

    /// <summary>One vessel of the build: what the renderer holds for it once it
    /// accepted (<paramref name="prev"/> itself when nothing but the trail
    /// changed), and what to send for that, null for nothing.</summary>
    private (SentVessel Vessel, AisVesselPayload? Send) Diff(AisVessel v, double lat, double lon,
        in TargetThreat threat, in AisPayloadBuilder.Tick tick, SentVessel? prev, bool full)
    {
        var payload = AisPayloadBuilder.Build(v, lat, lon, in threat, in tick);
        var key = AisPayloadBuilder.KeyOf(v, tick.Units.Length);
        var identity = prev is not null && prev.StaticKey == key ? prev.Static : AisPayloadBuilder.BuildStatic(v, key);

        // Trail bookkeeping runs every tick so expiry is tracked
        // even for vessels with nothing else to send.
        _trailBuffer.Push(v.Context, lat, lon, tick.NowUtc);
        if (full || prev is null)
        {
            var trail = _trailBuffer.GetCoords(v.Context);
            _trailBuffer.MarkSynced(v.Context);
            return (new SentVessel(payload, identity, key), payload with { Static = identity, Trail = trail });
        }

        var delta = _trailBuffer.ConsumeDelta(v.Context);
        bool payloadChanged = payload != prev.Payload;
        bool identityChanged = identity != prev.Static;
        var vessel = payloadChanged || !ReferenceEquals(identity, prev.Static)
            ? new SentVessel(payload, identity, key)
            : prev;
        if (!payloadChanged && !identityChanged && delta.IsEmpty) return (vessel, null);
        return (vessel, payload with
        {
            Static = identityChanged ? identity : null,
            TrailAppend = delta.Append,
            TrailTrim = delta.Trim,
        });
    }

    private void SwapSent(Dictionary<string, SentVessel> next)
    {
        _spare = _sent;
        _sent = next;
    }

    private static string[] RemovedContexts(
        Dictionary<string, SentVessel> sent, Dictionary<string, SentVessel> next)
    {
        int count = 0;
        foreach (var ctx in sent.Keys)
            if (!next.ContainsKey(ctx)) count++;
        if (count == 0) return [];
        var removed = new string[count];
        int i = 0;
        foreach (var ctx in sent.Keys)
            if (!next.ContainsKey(ctx)) removed[i++] = ctx;
        return removed;
    }

    /// <summary>Returns true with the unwrapped finite lat/lon when the
    /// vessel's position is publishable. COG / SOG may be null (radar
    /// ARPA pre-tracking) but not non-finite: the payload holds finite
    /// numbers only (<see cref="AisVesselPayload"/>).</summary>
    private static bool TryGuardFiniteInputs(AisVessel v, out double lat, out double lon)
    {
        lat = lon = double.NaN;
        if (v.Latitude is not double vLat || !double.IsFinite(vLat)) return false;
        if (v.Longitude is not double vLon || !double.IsFinite(vLon)) return false;
        if (v.CourseOverGround is double vCog && !double.IsFinite(vCog)) return false;
        if (v.SpeedOverGround is double vSog && !double.IsFinite(vSog)) return false;
        lat = vLat;
        lon = vLon;
        return true;
    }

    /// <summary>One-per-minute cap on finite-check skip logs so a vessel
    /// spamming non-finite deltas can't flood the log.</summary>
    private DateTime _lastSkipFiniteLogUtc = DateTime.MinValue;
    private static readonly TimeSpan SkipLogInterval = TimeSpan.FromMinutes(1);

    private void LogSkippedFiniteCheck(AisVessel v, DateTime nowUtc)
    {
        if ((nowUtc - _lastSkipFiniteLogUtc) < SkipLogInterval) return;
        _lastSkipFiniteLogUtc = nowUtc;
        _logger.LogWarning(
            "[ais] {Context} not drawn, a number is not finite (lat={Lat} lon={Lon} cog={Cog} sog={Sog}; at most one such line a minute)",
            v.Context, v.Latitude, v.Longitude, v.CourseOverGround, v.SpeedOverGround);
    }
}
