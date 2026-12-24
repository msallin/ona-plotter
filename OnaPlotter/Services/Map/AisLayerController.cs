using System.Globalization;
using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Builds the rendered AIS-target state from an <see cref="AisStore"/>
/// snapshot and pushes what changed through <see cref="IMapAisJs"/>.
/// Owns every presentation decision so the chart only draws them:
/// <list type="bullet">
/// <item><description>CPA + COLREGS classification (<c>Utilities.Cpa</c>,
/// <c>Utilities.Colregs</c>), dead-reckoned like the alarm rule.</description></item>
/// <item><description>Colour roles, staleness opacity, label visibility,
/// CPA overlay mode, name fallbacks, popup range / bearing
/// (<see cref="AisVesselPresentation"/>).</description></item>
/// <item><description>Harbor-mode + position filter via
/// <c>HarborAisFilter.Apply</c>.</description></item>
/// <item><description>The chip follows whichever source raises the
/// target's CPA alarm, so chart and banner agree: a showing Collision
/// Alerts plugin alarm paints the target red (a warning amber), and a
/// target the plugin covers (<see cref="ICollisionAlertSource.CoversTarget"/>)
/// never turns red from the local classification alone, because the
/// local rule raises nothing for it (see <see cref="CombineWithPlugin"/>).
/// </description></item>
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
/// opened. The page kicks <see cref="PushAsync"/> on a 3 s timer;
/// tests drive it directly.
///
/// Threading: Blazor WASM is single-threaded; assumes every call runs on
/// the renderer's synchronisation context.
/// </summary>
public sealed class AisLayerController
{
    private readonly IMapAisJs _aisJs;
    private readonly AisStore _aisStore;
    private readonly IMooredVesselTracker _mooredTracker;
    private readonly ICpaThreatEvaluator _evaluator;
    private readonly IAppSettings _settings;
    private readonly ICollisionAlertSource _collisionSource;
    private readonly ServerNotificationStore _notifications;
    private readonly ISnoozeLedger _snoozes;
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
    internal sealed record SentVessel(AisVesselPayload Payload, AisVesselStatic Static, StaticKey StaticKey);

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

    /// <summary>Inputs to <see cref="AisVesselStatic"/>.</summary>
    internal readonly record struct StaticKey(
        string? Name, string? Mmsi, string? Callsign, string? ShipType,
        double? LoaM, double? BeamM, bool Buddy, bool Radar, string Context);

    private int _seq;
    /// <summary>True until the renderer has accepted a full snapshot, and
    /// again after any failed or refused push or a reset.</summary>
    private bool _needsFull = true;
    /// <summary>A push is awaiting the renderer. A timer tick that lands
    /// meanwhile is skipped: a second delta built on the same base would
    /// be refused and force a full resend.</summary>
    private bool _inFlight;
    /// <summary>Bumped by <see cref="ResetAsync"/>. A push the renderer
    /// answered after a reset was answered by the renderer that lost its
    /// state, so its acceptance proves nothing.</summary>
    private int _resetGeneration;
    /// <summary>The push in flight, or the last one; what a reset during
    /// a push awaits.</summary>
    private Task _pushTask = Task.CompletedTask;

    /// <summary>Inputs of the last successful push; when all are unchanged
    /// and <see cref="MaxSkipInterval"/> hasn't elapsed the tick is a
    /// no-op without building anything.</summary>
    private int _lastPushedVersion = -1;
    private double? _lastOwnLat, _lastOwnLon, _lastOwnCog, _lastOwnSog;
    private bool _lastHarborMode;
    private bool _lastLocalCpaOff;
    private int _lastNotificationsVersion = -1;
    private int _lastSnoozeVersion = -1;
    private CollisionAlertsQuiet _lastQuiet;
    // The popups' T / M and offset: a preference flip or the first
    // variation changes every popup's text without any AIS delta.
    private ShownReference _lastShown;
    private bool _lastAnchorActive;
    private double? _lastAnchorMaxRadius;
    private double _lastInactiveMinutes = double.NaN;
    private DateTime _lastPushedAtUtc = DateTime.MinValue;

    /// <summary>Maximum quiet window before the skip optimisation gives
    /// up and rebuilds anyway, so time-driven state (moored-vessel dwell
    /// expiry, staleness fade, dead-reckoned CPA) still surfaces.</summary>
    internal static readonly TimeSpan MaxSkipInterval = TimeSpan.FromSeconds(5);

    public AisLayerController(
        IMapAisJs aisJs,
        AisStore aisStore,
        IMooredVesselTracker mooredTracker,
        ICpaThreatEvaluator evaluator,
        IAppSettings settings,
        ICollisionAlertSource collisionSource,
        ServerNotificationStore notifications,
        ISnoozeLedger snoozes,
        TimeProvider time,
        ILogger<AisLayerController> logger)
    {
        _aisJs = aisJs ?? throw new ArgumentNullException(nameof(aisJs));
        _aisStore = aisStore ?? throw new ArgumentNullException(nameof(aisStore));
        _mooredTracker = mooredTracker ?? throw new ArgumentNullException(nameof(mooredTracker));
        _evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _collisionSource = collisionSource ?? throw new ArgumentNullException(nameof(collisionSource));
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _snoozes = snoozes ?? throw new ArgumentNullException(nameof(snoozes));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _latest = _sent;
    }

    /// <summary>
    /// Every target of the latest build, as the chart chip shows it
    /// (position, rotation, colour role, CPA band), whether or not the
    /// renderer accepted the push: a chart engine that lost its GPU
    /// context refuses pushes, and the relative-plot fallback that stands
    /// in for it must still follow the boats. Empty before the first
    /// push. Enumerate it synchronously: the next push refills the
    /// dictionary it reads.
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
        /// (a push hanging on a dead renderer, the page's timer gone).</summary>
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
    /// render pass; the next tick resends a full snapshot. A tick that
    /// lands while a push is in flight is skipped.
    /// </summary>
    public Task PushAsync(NavigationData ownship)
    {
        if (ownship is null || _inFlight) return Task.CompletedTask;
        // PushLoopAsync marks the push in flight before its first await.
        _pushTask = PushLoopAsync(ownship);
        return _pushTask;
    }

    private async Task PushLoopAsync(NavigationData ownship)
    {
        _inFlight = true;
        try
        {
            int generation;
            do
            {
                generation = _resetGeneration;
                await PushOnceAsync(ownship, generation);
                // A reset that landed while the renderer was answering is
                // served here, at once, instead of on the next tick.
            } while (generation != _resetGeneration);
        }
        finally
        {
            _inFlight = false;
        }
    }

    /// <summary>
    /// The renderer lost what it drew (GPU context loss, engine
    /// re-initialisation): sends a full snapshot
    /// (<see cref="AisUpdatePayload.FullSnapshot"/> as its base) of every
    /// target, its CPA band as the chart chip shows it. The returned task
    /// completes once the snapshot was answered. A push already in flight
    /// finishes first, its answer counting for nothing, and sends the
    /// snapshot from its own <see cref="NavigationData"/> (the page's one
    /// instance) before its task, which this returns, completes.
    /// Idempotent: each call sends a full snapshot of the same state.
    /// </summary>
    public Task ResetAsync(NavigationData ownship)
    {
        _needsFull = true;
        _resetGeneration++;
        return _inFlight ? _pushTask : PushAsync(ownship);
    }

    private async Task PushOnceAsync(NavigationData ownship, int generation)
    {
        int storeVersion = _aisStore.Version;
        bool harbor = _settings.HarborMode;
        bool localCpaOff = LocalCpaOff(ownship);
        double inactiveMinutes = _settings.AisInactiveMinutes;
        // A plugin alarm arming or clearing, or the plugin going quiet,
        // changes chips without any AIS delta.
        int notificationsVersion = _notifications.Version;
        // A snooze set from the banner or the popup drops the chip at once.
        int snoozeVersion = _snoozes.SnoozeVersion;
        var quiet = _collisionSource.Quiet;
        var shown = ownship.ShownReference;
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        if (!_needsFull
            && storeVersion == _lastPushedVersion
            && ownship.Latitude == _lastOwnLat
            && ownship.Longitude == _lastOwnLon
            && ownship.CourseOverGroundTrueResolved == _lastOwnCog
            && ownship.SpeedOverGroundLastKnown == _lastOwnSog
            && harbor == _lastHarborMode
            && localCpaOff == _lastLocalCpaOff
            && ownship.AnchorActive == _lastAnchorActive
            && ownship.AnchorMaxRadius == _lastAnchorMaxRadius
            && inactiveMinutes.Equals(_lastInactiveMinutes)
            && notificationsVersion == _lastNotificationsVersion
            && snoozeVersion == _lastSnoozeVersion
            && quiet == _lastQuiet
            && shown == _lastShown
            && (nowUtc - _lastPushedAtUtc) < MaxSkipInterval)
        {
            return;
        }

        try
        {
            bool accepted = await BuildAndSendAsync(ownship, nowUtc, full: _needsFull);
            // A reset during the await set _needsFull, so a refused delta is
            // never retried at the renderer the reset replaced.
            if (!accepted && !_needsFull)
            {
                // The renderer lost the base this delta applies to (map
                // re-init); answer with a full snapshot straight away.
                accepted = await BuildAndSendAsync(ownship, nowUtc, full: true);
            }
            if (generation != _resetGeneration)
            {
                // Answered by the renderer the reset replaced: PushAsync
                // sends the full snapshot next.
                _needsFull = true;
                return;
            }
            _needsFull = !accepted;
            if (!accepted) return;

            _lastPushedVersion = storeVersion;
            _lastOwnLat = ownship.Latitude;
            _lastOwnLon = ownship.Longitude;
            _lastOwnCog = ownship.CourseOverGroundTrueResolved;
            _lastOwnSog = ownship.SpeedOverGroundLastKnown;
            _lastHarborMode = harbor;
            _lastLocalCpaOff = localCpaOff;
            _lastAnchorActive = ownship.AnchorActive;
            _lastAnchorMaxRadius = ownship.AnchorMaxRadius;
            _lastInactiveMinutes = inactiveMinutes;
            _lastNotificationsVersion = notificationsVersion;
            _lastSnoozeVersion = snoozeVersion;
            _lastQuiet = quiet;
            _lastShown = shown;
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

    /// <summary>Per-tick own-ship state shared by every per-vessel
    /// computation.</summary>
    private readonly record struct OwnContext(
        Cpa.OwnSnapshot Snap,
        double Lat, double Lon, double Cog, double Sog,
        Colregs.VesselType OwnType);

    /// <summary>Per-vessel CPA + COLREGS bundle. Default (all null, threat
    /// None) is "no closing encounter".</summary>
    /// <param name="FromLat">Latitude the CPA was computed from: the
    /// target dead-reckoned to now (see <see cref="AisDeadReckoning"/>),
    /// so the CPA-point overlay starts from the same place.</param>
    private readonly record struct VesselThreat(
        double? CpaNm, double? TcpaMin,
        Cpa.Threat Threat,
        Colregs.Result? Colregs,
        double FromLat = 0, double FromLon = 0,
        DateTime? SnoozedUntil = null);

    /// <summary>Per-tick inputs that are the same for every vessel.</summary>
    /// <param name="CpaOwn">Own state for <see cref="ICpaThreatEvaluator"/>
    /// (the same one the alarm rule builds), null without an own fix.</param>
    /// <param name="Shown">The reference the popup's COG / HDG / BRG are
    /// printed in (the helm's course reference).</param>
    private readonly record struct TickContext(
        OwnContext? Own, CpaOwnState? CpaOwn, double? OwnLat, double? OwnLon, DateTime NowUtc,
        double CogVectorMinutes, double InactiveSeconds,
        bool LocalCpaOff, ShownReference Shown);

    /// <summary>Builds this tick's state, diffs it against
    /// <see cref="_sent"/> (unless <paramref name="full"/>), and sends.
    /// Returns whether the renderer accepted it; on acceptance
    /// <see cref="_sent"/> becomes the new state.</summary>
    private async Task<bool> BuildAndSendAsync(NavigationData ownship, DateTime nowUtc, bool full)
    {
        var tick = BuildTickContext(ownship, nowUtc);
        FillPluginAlarms();
        var all = _aisStore.GetVessels();
        _evaluator.Cleanup(all);
        // Harbor mode hides moored boats, but never a distress beacon
        // (HarborAisFilter keeps those) nor one the plugin is alarming on:
        // the banner would sound for a hull not drawn. (The local CPA rule
        // raises nothing in Harbor mode.)
        var visible = HarborAisFilter.Apply(all, _mooredTracker, _settings.HarborMode, nowUtc,
            _pluginAlarms.Count == 0 ? null : v => _pluginAlarms.ContainsKey(v.Context));

        var next = _spare;
        // A refused build is the latest until this one completes; never
        // let a reader see the dictionary half filled.
        if (ReferenceEquals(_latest, next)) _latest = _sent;
        next.Clear();
        var changed = new List<AisVesselPayload>(full ? visible.Count : 8);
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
                var threat = ComputeVesselThreat(in tick, v);
                var combined = CombineWithPlugin(threat.Threat, PluginSeverityFor(v),
                    threat.Threat == Cpa.Threat.Alarm && _collisionSource.CoversTarget(v, nowUtc));
                DateTime? snoozedUntil = v.IsBuddy ? null : _snoozes.SnoozedUntil(v.Context);
                combined = CapForSnooze(combined, snoozedUntil is not null);
                if (combined != threat.Threat) threat = threat with { Threat = combined };
                if (snoozedUntil is not null) threat = threat with { SnoozedUntil = snoozedUntil };
                _sent.TryGetValue(v.Context, out var prev);
                var payload = BuildPayload(v, vLat, vLon, in threat, in tick, prev?.Payload);
                var key = StaticKeyFor(v);
                var stat = prev is not null && prev.StaticKey == key ? prev.Static : BuildStatic(v, key);

                // Trail bookkeeping runs every tick so expiry is tracked
                // even for vessels with nothing else to send.
                _trailBuffer.Push(v.Context, vLat, vLon, nowUtc);
                bool payloadChanged = payload != prev?.Payload;
                next[v.Context] = prev is not null && !payloadChanged && ReferenceEquals(stat, prev.Static)
                    ? prev
                    : new SentVessel(payload, stat, key);

                if (full || prev is null)
                {
                    var trail = _trailBuffer.GetCoords(v.Context);
                    _trailBuffer.MarkSynced(v.Context);
                    changed.Add(payload with { Static = stat, Trail = trail });
                    continue;
                }
                var delta = _trailBuffer.ConsumeDelta(v.Context);
                bool staticChanged = !ReferenceEquals(stat, prev.Static) && stat != prev.Static;
                if (staticChanged || payloadChanged || !delta.IsEmpty)
                {
                    changed.Add(payload with
                    {
                        Static = staticChanged ? stat : null,
                        TrailAppend = delta.Append,
                        TrailTrim = delta.Trim,
                    });
                }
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

        string[] removed = full ? [] : RemovedContexts(_sent, next);

        if (!full && changed.Count == 0 && removed.Length == 0)
        {
            SwapSent(next);
            return true;
        }

        int seq = _seq + 1;
        var update = new AisUpdatePayload(
            Seq: seq,
            BaseSeq: full ? AisUpdatePayload.FullSnapshot : _seq,
            Vessels: changed.ToArray(),
            Removed: removed);
        bool accepted = await _aisJs.UpdateAisTargetsAsync(update);
        if (accepted)
        {
            _seq = seq;
            SwapSent(next);
        }
        return accepted;
    }

    /// <summary>Showing server CPA alarms by this plotter's target key,
    /// refilled once per tick: the highest severity per target. The
    /// Collision Alerts plugin's are left out while they are switched off
    /// here, since the banner then shows none of them either; another
    /// plugin's (SK Derived Data) always show.</summary>
    private readonly Dictionary<string, AlarmSeverity> _pluginAlarms = new(StringComparer.Ordinal);

    private void FillPluginAlarms()
    {
        _pluginAlarms.Clear();
        if (_notifications.Count == 0) return;
        bool collisionAlertsOff = AlarmRuleId.CollisionAlerts.IsDisabledIn(_settings.DisabledAlarmRules);
        foreach (var n in _notifications.Active)
        {
            // Hidden by an acknowledge: the banner shows nothing for it.
            if (n.HiddenByAcknowledge) continue;
            string key;
            if (CollisionAlertsAlarmRule.Owns(n.Path))
            {
                if (collisionAlertsOff) continue;
                key = CollisionAlertsAlarmRule.TargetKeyOf(n);
            }
            else if (ClosestApproachPublishers.IsOtherPublisherKey(n.Path))
            {
                key = ServerNotificationsAlarmRule.OtherServerCpaTargetKey(n);
            }
            else
            {
                continue;
            }
            if (!_pluginAlarms.TryGetValue(key, out var prior) || n.Severity > prior)
                _pluginAlarms[key] = n.Severity;
        }
    }

    private AlarmSeverity? PluginSeverityFor(AisVessel v)
        => _pluginAlarms.Count != 0 && _pluginAlarms.TryGetValue(v.Context, out var s) ? s : null;

    /// <summary>
    /// The chip's threat band given the local classification, the
    /// target's showing plugin alarm (null when none) and whether the
    /// plugin covers the target, so the chip turns red exactly when a
    /// CPA alarm can be raised for the boat:
    /// <list type="bullet">
    /// <item>plugin alarm -> <see cref="Cpa.Threat.Alarm"/>; plugin
    /// warning -> at least <see cref="Cpa.Threat.Warn"/>.</item>
    /// <item>covered: the local rule leaves the boat to the plugin, so its
    /// own classification is capped at a warning.</item>
    /// <item>not covered: the local classification stands (the local rule
    /// raises its own alarm).</item>
    /// </list>
    /// </summary>
    internal static Cpa.Threat CombineWithPlugin(Cpa.Threat local, AlarmSeverity? plugin, bool covered)
    {
        var own = covered && local == Cpa.Threat.Alarm ? Cpa.Threat.Warn : local;
        var fromPlugin = plugin switch
        {
            AlarmSeverity.Danger => Cpa.Threat.Alarm,
            AlarmSeverity.Warn => Cpa.Threat.Warn,
            null => Cpa.Threat.None,
            _ => throw new ArgumentOutOfRangeException(nameof(plugin), plugin, null),
        };
        return own > fromPlugin ? own : fromPlugin;
    }

    /// <summary>A snoozed boat raises no banner from any CPA source, so its
    /// chip stops short of the alarm band: it stays visible as a warning
    /// (the geometry has not changed) but no longer pulses red.</summary>
    internal static Cpa.Threat CapForSnooze(Cpa.Threat threat, bool snoozed)
        => snoozed && threat == Cpa.Threat.Alarm ? Cpa.Threat.Warn : threat;

    /// <summary>True while <see cref="CpaAlarmRule"/> raises nothing: Harbor
    /// mode, the CPA switch off, or own fix or motion lost. The chip then shows
    /// no local band, as the banner shows no local alarm.</summary>
    internal static bool LocalCpaOff(NavigationData own, IAppSettings settings)
        => settings.HarborMode
            || AlarmRuleId.Cpa.IsDisabledIn(settings.DisabledAlarmRules)
            || own.IsFixOrMotionLost;

    private bool LocalCpaOff(NavigationData own) => LocalCpaOff(own, _settings);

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

    private TickContext BuildTickContext(NavigationData ownship, DateTime nowUtc)
    {
        return new TickContext(
            Own: TryBuildOwnContext(ownship, _settings.OwnVesselType),
            // Same own state as the alarm rule, so chip and banner agree.
            CpaOwn: CpaOwnState.From(ownship, _settings.CpaZoneSet),
            OwnLat: ownship.Latitude is double la && double.IsFinite(la) ? la : null,
            OwnLon: ownship.Longitude is double lo && double.IsFinite(lo) ? lo : null,
            NowUtc: nowUtc,
            CogVectorMinutes: _settings.AisCogVectorMinutes,
            InactiveSeconds: _settings.AisInactiveMinutes * 60.0,
            LocalCpaOff: LocalCpaOff(ownship),
            Shown: ownship.ShownReference);
    }

    /// <summary>Returns true with the unwrapped finite lat/lon when the
    /// vessel's position is publishable. COG / SOG may be null (radar
    /// ARPA pre-tracking) but not non-finite, which would trip JSON
    /// serialisation of the whole push.</summary>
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

    private static OwnContext? TryBuildOwnContext(NavigationData ownship, string ownVesselType)
    {
        // True-north COG: AIS target COG is true, so the own CPA point and
        // COLREGS must be too, whatever the HUD displays. Strict: without a
        // true (or corrected) COG there is no own context, so no own CPA
        // point is drawn and no COLREGS label given; the alarm band still
        // comes from CpaOwnState's approximate course. Last known through
        // a short GPS gap, as the alarm.
        double? ownCog = ownship.CourseOverGroundTrueStrictLastKnown;
        double? ownSog = ownship.SpeedOverGroundLastKnown;
        var snap = Cpa.PrecomputeOwn(
            ownship.Latitude ?? double.NaN, ownship.Longitude ?? double.NaN,
            ownCog, ownSog);
        if (snap is null) return null;
        var ownType = ownVesselType == "sail"
            ? Colregs.VesselType.Sail
            : Colregs.VesselType.Power;
        return new OwnContext(
            snap.Value,
            ownship.Latitude!.Value, ownship.Longitude!.Value,
            ownCog!.Value, ownSog!.Value,
            ownType);
    }

    /// <summary>CPA + threat band for a single target, from the shared
    /// <see cref="ICpaThreatEvaluator"/> (the alarm rule's own judgement).
    /// COLREGS runs only for Warning / Danger targets: the rules apply to
    /// closing encounters, and skipping the rest saves most Classify calls
    /// in a busy harbour.</summary>
    private VesselThreat ComputeVesselThreat(in TickContext tick, AisVessel v)
    {
        if (tick.CpaOwn is not { } cpaOwn) return default;
        Cpa.Threat threat;
        Cpa.Passage? passage;
        AisDeadReckoning.Position? from;
        if (tick.LocalCpaOff)
        {
            // The local CPA rule raises nothing (Harbor mode, switched off,
            // own fix lost), so the local judgement paints nothing either (a
            // server plugin's alarm still reaches the chip through
            // CombineWithPlugin); the popup keeps its CPA figures.
            threat = Cpa.Threat.None;
            from = v.IsBuddy ? null : AisDeadReckoning.PositionAt(v, tick.NowUtc);
            passage = from is { } f
                ? Cpa.ComputePassage(cpaOwn.Snap, f.Latitude, f.Longitude, v.CourseOverGround, v.SpeedOverGround)
                : null;
        }
        else
        {
            var a = _evaluator.Assess(v, cpaOwn, tick.NowUtc);
            (threat, passage, from) = (a.Threat, a.Passage, a.From);
        }
        if (passage is not { } p || from is not { } tgt) return default;

        Colregs.Result? colregs = null;
        if (threat != Cpa.Threat.None && tick.Own is { } own
            && v.CourseOverGround is double vCog && v.SpeedOverGround is double vSog)
        {
            // Own type from the helm setting, target from
            // design.aisShipType; mixed propulsion overrides the role by
            // Rule 18.
            colregs = Colregs.Classify(
                own.Lat, own.Lon, own.Cog, own.Sog,
                tgt.Latitude, tgt.Longitude, vCog, vSog,
                own.OwnType, Colregs.FromAisShipType(v.ShipType));
        }
        return new VesselThreat(p.CpaNm, p.TcpaMin, threat, colregs, tgt.Latitude, tgt.Longitude);
    }

    private static StaticKey StaticKeyFor(AisVessel v) => new(
        v.Name, v.Mmsi, v.Callsign, v.ShipType,
        v.LengthOverallMeters, v.BeamMeters,
        v.IsBuddy, AisVesselPresentation.IsRadar(v), v.Context);

    private static AisVesselStatic BuildStatic(AisVessel v, StaticKey key) => new()
    {
        Name = v.Name,
        Mmsi = v.Mmsi,
        Buddy = key.Buddy,
        Radar = key.Radar,
        SartCategory = AisSart.CategoryFromAny(v.Mmsi, v.Context),
        GlyphCategory = key.Radar ? null : AisPalette.ShipTypeCategory(v.ShipType),
        ShipColor = AisPalette.ShipTypeColor(v.ShipType),
        DisplayName = AisVesselPresentation.DisplayName(v.Name, v.Mmsi, key.Buddy),
        Title = AisVesselPresentation.Title(v.Name, v.Callsign, v.Mmsi, key.Buddy),
        Subtitle = AisVesselPresentation.Subtitle(v.Mmsi, v.Callsign, v.ShipType,
            v.LengthOverallMeters, v.BeamMeters),
    };

    /// <summary>Resolves every rendered field of one vessel. Static and
    /// trail fields are left unset; the diff fills them in.</summary>
    private static AisVesselPayload BuildPayload(
        AisVessel v, double vLat, double vLon, in VesselThreat threat, in TickContext tick,
        AisVesselPayload? prev)
    {
        bool radar = AisVesselPresentation.IsRadar(v);
        bool beacon = v.IsDistressBeacon;
        bool alarm = threat.Threat == Cpa.Threat.Alarm;
        double ageSec = (tick.NowUtc - v.LastAisSeen).TotalSeconds;
        string? displayName = AisVesselPresentation.DisplayName(v.Name, v.Mmsi, v.IsBuddy);

        var vec = GeoMath.VectorEnd(vLat, vLon, v.CourseOverGround, v.SpeedOverGround, tick.CogVectorMinutes);

        // CPA endpoints: the target's projected position at TCPA, and own
        // ship's at the same instant; the overlay draws the segment
        // between them as the actual closest approach.
        // A boat the CPA math counts as stopped (below Cpa.StationaryMs, or
        // own ship at anchor) stays where it is.
        double? cpaLat = null, cpaLon = null, ownCpaLat = null, ownCpaLon = null;
        if (threat.Threat != Cpa.Threat.None
            && threat.TcpaMin is double tcpaMin and > 0
            && v.SpeedOverGround is double sog
            && (v.CourseOverGround ?? (sog < Cpa.StationaryMs ? 0.0 : null)) is double cog)
        {
            double tgtSog = sog < Cpa.StationaryMs ? 0 : sog;
            (cpaLat, cpaLon) = GeoMath.DestPoint(threat.FromLat, threat.FromLon, cog, tgtSog * tcpaMin * 60.0);
            if (tick.Own is { } own)
            {
                double ownSog = tick.CpaOwn is { } co && co.Snap.SogMs >= Cpa.StationaryMs ? co.Snap.SogMs : 0;
                (ownCpaLat, ownCpaLon) = GeoMath.DestPoint(own.Lat, own.Lon, own.Cog, ownSog * tcpaMin * 60.0);
            }
        }
        var overlay = AisVesselPresentation.CpaOverlay(threat.Threat, threat.TcpaMin, cpaLat is not null);
        bool closing = threat.TcpaMin is > 0;

        var colregs = threat.Colregs is { Category: not Colregs.Category.Indeterminate } r ? r : (Colregs.Result?)null;

        double? rangeNm = null, bearingRad = null;
        if (tick.OwnLat is double oLat && tick.OwnLon is double oLon)
        {
            rangeNm = AisVesselPresentation.Round(
                GeoMath.HaversineMeters(oLat, oLon, vLat, vLon) / Format.MetersPerNm, 2);
            bearingRad = GeoMath.BearingDeg(oLat, oLon, vLat, vLon) * GeoMath.DegToRad;
        }

        return new AisVesselPayload
        {
            Context = v.Context,
            Lat = vLat,
            Lon = vLon,
            RotationRad = AisVesselPresentation.RotationRad(beacon, v.CourseOverGround, v.Heading),
            MarkerTone = AisVesselPresentation.MarkerTone(radar, v.IsBuddy, alarm),
            VectorTone = AisVesselPresentation.VectorTone(radar, v.IsBuddy),
            Pulse = alarm && !beacon,
            // SART beacons and buddies keep full opacity: life-safety
            // transmitters drop out briefly and still matter, and the
            // "where's my friend" workflow tolerates lateness.
            Opacity = beacon || v.IsBuddy ? null : StalenessOpacity.Compute(ageSec, tick.InactiveSeconds),
            Label = AisVesselPresentation.Label(
                displayName, ageSec, tick.InactiveSeconds, beacon, v.IsBuddy),
            VectorEndLat = vec?.Lat,
            VectorEndLon = vec?.Lon,
            CpaThreat = ThreatToWireString(threat.Threat),
            CpaOverlay = overlay,
            CpaNm = closing ? AisVesselPresentation.Round(threat.CpaNm, 2) : null,
            TcpaMin = closing ? AisVesselPresentation.Round(threat.TcpaMin, 0) : null,
            CpaPointLat = overlay == AisCpaOverlay.None ? null : cpaLat,
            CpaPointLon = overlay == AisCpaOverlay.None ? null : cpaLon,
            OwnCpaPointLat = overlay == AisCpaOverlay.None ? null : ownCpaLat,
            OwnCpaPointLon = overlay == AisCpaOverlay.None ? null : ownCpaLon,
            ColregsLabel = colregs is { } cl ? Colregs.ShortLabel(cl.Category) : null,
            ColregsRole = colregs is { } cr ? Colregs.RoleLabel(cr.Role) : null,
            ColregsGiveWay = colregs is { Role: Colregs.Role.GiveWay },
            Snoozable = !v.IsBuddy && threat.Threat != Cpa.Threat.None && threat.SnoozedUntil is null,
            SnoozedUntil = threat.SnoozedUntil?.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            SogKn = AisVesselPresentation.Round(v.SpeedOverGround * Format.MsToKnots, 1),
            // AIS courses and the bearing are true; printed in the helm's
            // course reference with its T / M (Directions).
            CogText = tick.Shown.Text(v.CourseOverGround),
            HeadingText = tick.Shown.Text(v.Heading),
            RangeNm = rangeNm,
            BearingText = bearingRad is null ? null : tick.Shown.Text(bearingRad),
            // Formatted once per new AIS report rather than per vessel per
            // push; the wire text has whole-second precision.
            LastAisSeen = prev is not null && prev.LastAisSeenTicks == v.LastAisSeen.Ticks
                ? prev.LastAisSeen
                : v.LastAisSeen.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            LastAisSeenTicks = v.LastAisSeen.Ticks,
        };
    }

    /// <summary>Wire string for the threat band. Pinned in
    /// <c>AisLayerControllerTests</c>; <c>AisCpaBand</c> reads it.</summary>
    internal static string ThreatToWireString(Cpa.Threat t) => t switch
    {
        Cpa.Threat.Alarm => "alarm",
        Cpa.Threat.Warn => "warn",
        Cpa.Threat.None => "none",
        _ => throw new ArgumentOutOfRangeException(nameof(t), t, null),
    };

    /// <summary>Reads back a band this controller wrote with
    /// <see cref="ThreatToWireString"/> (a consumer of
    /// <see cref="LatestTargets"/> takes the chip's band as it stands,
    /// never classifying again). Throws for any other text.</summary>
    internal static Cpa.Threat ThreatFromWireString(string wire) => wire switch
    {
        "alarm" => Cpa.Threat.Alarm,
        "warn" => Cpa.Threat.Warn,
        "none" => Cpa.Threat.None,
        _ => throw new ArgumentOutOfRangeException(nameof(wire), wire, null),
    };
}
