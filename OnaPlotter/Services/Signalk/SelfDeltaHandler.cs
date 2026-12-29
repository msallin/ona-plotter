using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// Routes own-vessel deltas. Most paths are plain numbers that
/// <see cref="NavigationData.Apply"/> understands; the ones whose wire
/// shape needs interpretation (positions, course parents, anchor
/// clears, course-provider notification flags) have an entry in
/// <see cref="ExactPaths"/>. Two subtrees are forwarded to other
/// handlers: <c>radars.*</c> (power, range and antenna controls into the radar
/// state store, ARPA targets into the AIS store) and
/// <c>notifications.*</c> (server alarms).
/// <para>Lookup order per value:</para>
/// <list type="number">
/// <item><see cref="ExactPaths"/>; a handler may decline a shape it
/// doesn't own (<see cref="Outcome.NotHandled"/>) and let the value fall
/// through.</item>
/// <item><c>radars.</c> / <c>notifications.</c> prefixes.</item>
/// <item>Generic: bool -> <see cref="NavigationData.ApplyBool"/>, string
/// -> <see cref="NavigationData.ApplyString"/>, then number ->
/// <see cref="NavigationData.Apply"/>.</item>
/// </list>
/// When adding a self path:
/// 1. Subscribe it in the matching tier in <c>SignalkClient.Tiers</c>.
/// 2. If it is a number / bool / string, add the case to the matching
///    <c>NavigationData.Apply*</c> switch; nothing to do here. One that
///    never goes stale but belongs to the boat or its server is a
///    <see cref="VesselValue{T}"/> there, listed in <c>VesselValues</c>.
/// 3. Otherwise add an <see cref="ExactPaths"/> entry.
/// </summary>
internal sealed class SelfDeltaHandler
{
    private enum Outcome
    {
        /// <summary>Shape not owned by this handler; try the generic path.</summary>
        NotHandled,
        /// <summary>Consumed without changing navigation state.</summary>
        Handled,
        /// <summary>Consumed and navigation state changed.</summary>
        Changed,
    }

    private delegate Outcome PathHandler(SelfDeltaHandler self, string path, DeltaValue value);

    private const string PerpendicularPassedNotification = "notifications.navigation.course.perpendicularPassed";
    private const string ArrivalCircleEnteredNotification = "notifications.navigation.course.arrivalCircleEntered";

    private static readonly Dictionary<string, PathHandler> ExactPaths = new(StringComparer.Ordinal)
    {
        ["communication.callsignVhf"] = static (h, _, v) => h.OnCallsign(v),
        ["name"] = static (h, _, v) => h.OnName(v),
        ["mmsi"] = static (h, _, v) => h.OnMmsi(v),
        // The root: { "name": "Ona", "mmsi": "269123456" }.
        [""] = static (h, _, v) => h.OnIdentity(v),
        [SkPaths.Navigation.Position] = static (h, _, v) => h.OnPosition(v),
        [SkPaths.Navigation.Anchor.Position] = static (h, _, v) => h.OnAnchorPosition(v),
        [SkPaths.Navigation.Anchor.MaxRadius] = static (h, _, v) => h.OnAnchorMaxRadius(v),
        [SkPaths.Navigation.Course.ActiveRoute] = static (h, _, v) => h.OnActiveRoute(v),
        [SkPaths.Navigation.Course.ActiveRouteHref] = static (h, _, v) => h.ClearCourseIfNull(v),
        [SkPaths.Navigation.Course.NextPoint] = static (h, _, v) => h.OnNextPoint(v),
        [SkPaths.Navigation.Course.NextPointPosition] = static (h, _, v) => h.OnNextPointPosition(v),
        [SkPaths.Navigation.Course.PreviousPoint] = static (h, _, v) => h.OnPreviousPoint(v),
        [SkPaths.Navigation.Course.PreviousPointPosition] = static (h, _, v) => h.OnPreviousPointPosition(v),
        [PerpendicularPassedNotification] = static (h, p, v) => h.OnCourseNotification(p, v),
        [ArrivalCircleEnteredNotification] = static (h, p, v) => h.OnCourseNotification(p, v),
        [SkPaths.Navigation.CollisionAlerts.Status] = static (h, _, v) => h.OnCollisionAlertsStatus(v),
        [SkPaths.Navigation.CollisionAlerts.Paused] = static (h, p, v) => h.OnCollisionAlertsPaused(p, v),
        [SkPaths.Environment.Tide.StationDistance] = static (h, _, v) => h.OnTideStationDistance(v),
    };

    /// <summary>The paths with a handler of their own.</summary>
    internal static IReadOnlyCollection<string> ShapedPaths => ExactPaths.Keys;

    private readonly NavigationData _data;
    private readonly AisDeltaHandler _radar;
    private readonly RadarControlDeltaHandler _radarControls;
    private readonly ServerNotificationDeltaHandler _notifications;
    private readonly ServerClockWatch _serverClock;
    private readonly ILogger _logger;

    public SelfDeltaHandler(NavigationData data, AisDeltaHandler radar,
        RadarControlDeltaHandler radarControls,
        ServerNotificationDeltaHandler notifications, ServerClockWatch serverClock, ILogger logger)
    {
        _data = data;
        _radar = radar;
        _radarControls = radarControls;
        _notifications = notifications;
        _serverClock = serverClock;
        _logger = logger;
    }

    /// <summary>VHF callsign for the helm vessel from
    /// <c>communication.callsignVhf</c>. Identity, not navigation, so it
    /// lives here rather than on <see cref="NavigationData"/> and its
    /// arrival does not count as a navigation change. It belongs to one
    /// vessel: <see cref="ForgetVessel"/> clears it with the self
    /// context.</summary>
    public string? OwnCallsign => _ownCallsign.Value;
    private readonly VesselValue<string?> _ownCallsign = new();

    /// <summary>The helm vessel's name; as <see cref="OwnCallsign"/>.</summary>
    public string? OwnName => _ownName.Value;
    private readonly VesselValue<string?> _ownName = new();

    /// <summary>The MMSI as told among the values, for a server that names
    /// the vessel by something else; as <see cref="OwnCallsign"/>.</summary>
    public string? ToldMmsi => _toldMmsi.Value;
    private readonly VesselValue<string?> _toldMmsi = new();

    /// <summary>What a read of the server's tree found: fills in what the
    /// stream of this connection has not told.</summary>
    public void SeedIdentity(VesselIdentity identity)
    {
        Seed(_ownName, identity.Name);
        Seed(_toldMmsi, identity.Mmsi);
        Seed(_ownCallsign, identity.CallSign);

        static void Seed(VesselValue<string?> value, string? read)
        {
            if (read is not null && (value.Value is null || value.IsCarriedOver)) value.Value = read;
        }
    }

    /// <summary>The connection ended: what is known of own boat may be
    /// another one's than what comes on the next.</summary>
    public void EndConnection()
    {
        _ownCallsign.CarryOver();
        _ownName.CarryOver();
        _toldMmsi.CarryOver();
        _data.EndConnection();
    }

    /// <summary>Another vessel is own boat from here on, or it isn't known
    /// which one is: drops what an earlier connection told of the last one,
    /// but the anchor (<see cref="NavigationData.ForgetLastAnchor"/>).</summary>
    public void ForgetVessel()
    {
        _ownCallsign.ForgetCarriedOver();
        _ownName.ForgetCarriedOver();
        _toldMmsi.ForgetCarriedOver();
        _data.ForgetVessel();
    }

    /// <summary>When the update being applied was observed; now when it
    /// carried no timestamp.</summary>
    private Observation _seen;

    /// <summary>The same instant on the server clock; null when it carried
    /// no timestamp.</summary>
    private DateTime? _serverUtc;

    /// <summary>Ticks of the update's own timestamp (server clock), 0 when
    /// it carried none. With <see cref="_source"/> it tells a cache replay
    /// or a provisional reading from a live one
    /// (<see cref="InstrumentReadings.Record"/>); it never ages anything.</summary>
    private long _sourceTicks;

    /// <summary><c>$source</c> of the update being applied; null when it
    /// carried none.</summary>
    private string? _source;

    /// <summary>Applies every value of a self-context delta. Returns true
    /// when navigation state (or the server notification set) changed.</summary>
    public bool Apply(SignalkDelta delta)
    {
        bool changed = false;
        foreach (var update in delta.Updates!)
        {
            _data.MarkDataReceived();
            if (update.Values is null) continue;
            // Handlers that age a value read the update's own timestamp
            // (e.g. "2025-01-01T12:00:00.000Z"), mapped onto the client
            // clock; null falls back to arrival time.
            bool hasTimestamp = SignalkTimestamp.TryParseUtc(update.Timestamp, out var ts);
            _serverUtc = hasTimestamp ? ts : null;
            _seen = _radar.Place(_serverUtc);
            _sourceTicks = hasTimestamp ? ts.Ticks : 0;
            _source = update.Source;
            if (hasTimestamp) _serverClock.Saw(_source, _radar.AgeOf(ts));

            foreach (var val in update.Values)
            {
                if (val.Path is null) continue;
                changed |= ApplyValue(val.Path, val.Value);
            }
        }
        return changed;
    }

    private bool ApplyValue(string path, DeltaValue value)
    {
        if (ExactPaths.TryGetValue(path, out var handler))
        {
            var outcome = handler(this, path, value);
            if (outcome != Outcome.NotHandled) return outcome == Outcome.Changed;
        }

        if (path.StartsWith("radars.", StringComparison.Ordinal))
        {
            // Radar state is not navigation state: neither branch
            // reports a change. A control's cached value is its current
            // one, so a replay may count as now (RadarStateStore).
            if (!_radarControls.Apply(path, value, _seen.Utc)) _radar.ApplyRadar(path, value, _serverUtc);
            return false;
        }

        // Generic server-side notifications land in the store so the
        // ServerNotificationsAlarmRule can surface them in the banner
        // stack on the next Evaluate tick. The course-provider flags
        // are exact paths above and never reach the store.
        if (path.StartsWith("notifications.", StringComparison.Ordinal))
        {
            return _notifications.Route(path, value, _source, _serverUtc);
        }

        // Plain booleans (leg-advance fallbacks and similar). ApplyBool
        // returns false for unknown paths so random bool fields don't
        // bind anywhere unexpected; the value then still gets a chance
        // below.
        if (value.TryGetBool(out var b) && _data.ApplyBool(path, b)) return true;

        // String-valued paths (route href, autopilot state, ...).
        if (value.TryGetString(out var s) && _data.ApplyString(path, s, _sourceTicks, _source)) return true;

        // Numbers, and nulls that withdraw an instrument reading.
        return _data.Apply(path, value, _sourceTicks, _source);
    }

    private Outcome OnCallsign(DeltaValue value)
    {
        if (value.IsNull) _ownCallsign.Value = null;
        else if (value.TryGetString(out var callsign)) _ownCallsign.Value = callsign;
        else return Outcome.NotHandled;
        return Outcome.Handled;
    }

    private Outcome OnName(DeltaValue value)
    {
        if (value.IsNull) _ownName.Value = null;
        else if (value.TryGetString(out var name)) _ownName.Value = name;
        else return Outcome.NotHandled;
        return Outcome.Handled;
    }

    private Outcome OnMmsi(DeltaValue value)
    {
        if (value.IsNull) _toldMmsi.Value = null;
        else if (value.TryGetString(out var mmsi)) _toldMmsi.Value = mmsi;
        else return Outcome.NotHandled;
        return Outcome.Handled;
    }

    private Outcome OnIdentity(DeltaValue value)
    {
        if (!value.TryGetElement(out var root) || root.ValueKind != JsonValueKind.Object) return Outcome.NotHandled;
        var told = SignalkIdentitySeeder.Read(root);
        _ownName.Value = told.Name ?? _ownName.Value;
        _toldMmsi.Value = told.Mmsi ?? _toldMmsi.Value;
        _ownCallsign.Value = told.CallSign ?? _ownCallsign.Value;
        return Outcome.Handled;
    }

    // A null position falls through to NavigationData.Apply, which
    // withdraws the fix.
    private Outcome OnPosition(DeltaValue value)
    {
        if (!value.IsObject) return Outcome.NotHandled;
        if (!value.TryGetLatLon(out var lat, out var lon)) return Outcome.Handled;
        _data.ApplyPosition(lat, lon, _sourceTicks, _source);
        return Outcome.Changed;
    }

    // Anchor position from signalk-anchoralarm-plugin. Delta shapes
    // observed from the plugin in the field:
    //   1. { lat, lon } object -> drop/update anchor
    //   2. JSON null, or the value property missing (some SK server
    //      versions) -> anchor weighed on another plotter ("Weigh
    //      Anchor" in the plugin UI, or freeboard-sk)
    // Anything else is ignored.
    private Outcome OnAnchorPosition(DeltaValue value)
    {
        if (value.TryGetLatLon(out var lat, out var lon))
        {
            _data.ApplyAnchorPosition(lat, lon);
            return Outcome.Changed;
        }
        if (value.IsNull)
        {
            _data.ClearAnchor();
            return Outcome.Changed;
        }
        return Outcome.Handled;
    }

    // A null maxRadius means "dropped, not armed" in the plugin's v2
    // two-step flow: a fresh subscription during the gap between Drop
    // and Set radius replays the pin followed by maxRadius null (the
    // value the previous raise left behind). Only the radius goes; the
    // pin clears on a null position, which the plugin sends on raise.
    // A number is the radius itself and goes through NavigationData.Apply.
    private Outcome OnAnchorMaxRadius(DeltaValue value)
    {
        if (!value.IsNull) return Outcome.NotHandled;
        _data.ClearAnchorRadius();
        return Outcome.Changed;
    }

    // Route activation: signalk-server v2's course API publishes the
    // activation as ONE delta on navigation.course.activeRoute with
    // value { href, name, reverse, pointIndex, pointTotal } and does
    // not emit the leaf paths separately. Fan the object out to the
    // leaves so a route activated externally (freeboard, a second
    // plotter, a REST call) reaches ActiveRouteHref.
    private Outcome OnActiveRoute(DeltaValue value)
    {
        if (value.TryGetElement(out var ar) && ar.ValueKind == JsonValueKind.Object)
        {
            if (ar.TryGetProperty("href", out var href) && href.ValueKind == JsonValueKind.String)
                _data.ApplyString(SkPaths.Navigation.Course.ActiveRouteHref, href.GetString());
            if (ar.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                _data.ApplyString(SkPaths.Navigation.Course.ActiveRouteName, name.GetString());
            // What the server does not send is unknown (no reverse: forward),
            // never a value left from an earlier route or leg. The direction
            // comes before the index, which counts in it.
            _data.ApplyBool(SkPaths.Navigation.Course.ActiveRouteReverse,
                ar.TryGetProperty("reverse", out var rev) && rev.ValueKind == JsonValueKind.True);
            _data.Apply(SkPaths.Navigation.Course.ActiveRoutePointIndex, NumberOrNaN(ar, "pointIndex"));
            _data.Apply(SkPaths.Navigation.Course.ActiveRoutePointTotal, NumberOrNaN(ar, "pointTotal"));
            return Outcome.Changed;
        }
        if (!value.IsNull) return Outcome.NotHandled;
        // Only the route is gone: the server sends this for a go-to as
        // well, again and again, and nulls the next point on its own when
        // the course is cleared.
        _data.ClearActiveRoute();
        return Outcome.Changed;
    }

    private static double NumberOrNaN(JsonElement parent, string member) =>
        parent.TryGetProperty(member, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
            ? d : double.NaN;

    // Course next-point: the server publishes either the parent object
    // ({type, position: {...}}) on a state change or the bare position
    // leaf on updates; a null parent means the course was cleared.
    private Outcome OnNextPoint(DeltaValue value)
    {
        if (value.TryGetLatLon(out var lat, out var lon))
        {
            _data.ApplyCourseNextPointPosition(lat, lon);
            return Outcome.Changed;
        }
        return ClearCourseIfNull(value);
    }

    private Outcome OnNextPointPosition(DeltaValue value)
    {
        if (!value.IsObject) return Outcome.NotHandled;
        if (!value.TryGetLatLon(out var lat, out var lon)) return Outcome.Handled;
        _data.ApplyCourseNextPointPosition(lat, lon);
        return Outcome.Changed;
    }

    // As the next point; a null parent means the leg has no start any more.
    private Outcome OnPreviousPoint(DeltaValue value)
    {
        if (value.IsNull) return _data.ClearCoursePreviousPoint() ? Outcome.Changed : Outcome.Handled;
        if (!value.TryGetLatLon(out var lat, out var lon)) return Outcome.NotHandled;
        _data.ApplyCoursePreviousPointPosition(lat, lon);
        return Outcome.Changed;
    }

    private Outcome OnPreviousPointPosition(DeltaValue value)
    {
        if (!value.IsObject) return Outcome.NotHandled;
        if (!value.TryGetLatLon(out var lat, out var lon)) return Outcome.Handled;
        _data.ApplyCoursePreviousPointPosition(lat, lon);
        return Outcome.Changed;
    }

    // Course cleared: after DELETE /navigation/course the server
    // publishes one of two shapes depending on version, and both must
    // clear:
    //   (a) navigation.course.activeRoute.href = null (course-provider
    //       plugin; the leaf flips to null)
    //   (b) navigation.course.nextPoint = null (signalk-server 2.x's
    //       course API nulls the parent instead of every leaf)
    // Other shapes fall through to the generic string / number paths.
    private Outcome ClearCourseIfNull(DeltaValue value)
    {
        if (!value.IsNull) return Outcome.NotHandled;
        _data.ClearCourse();
        return Outcome.Changed;
    }

    // Tide station distance: a number is the distance and goes through
    // NavigationData.Apply; null withdraws it (signalk-tides publishes
    // null for a configured station and when no station is in range), so
    // a stale distance can't keep flagging a station picked by hand.
    private Outcome OnTideStationDistance(DeltaValue value)
    {
        if (!value.IsNull) return Outcome.NotHandled;
        _data.ClearTideStationDistance();
        return Outcome.Changed;
    }

    // Collision Alerts status heartbeat:
    //   { evaluating: true, preset: "coastal", quiet: null } -> stored
    //   null                                                -> unknown
    //   anything else (malformed)                           -> not evaluating
    // Stamped with the update's timestamp on the client clock, so a value
    // replayed on resubscribe isn't mistaken for a fresh heartbeat; one
    // that tells no age has none until the next has come.
    /// <summary>The pause flag, published by the plugin on start and on
    /// every change. Seen from the plugin's own <c>$source</c> it is also
    /// the proof that the plugin is on this server
    /// (<see cref="NavigationData.CollisionAlertsSeen"/>), without which no
    /// closest-approach data stands in for the local CPA rule.</summary>
    private Outcome OnCollisionAlertsPaused(string path, DeltaValue value)
    {
        bool seen = ClosestApproachPublishers.IsCollisionAlerts(_source) && _data.MarkCollisionAlertsSeen();
        bool changed = _data.Apply(path, value);
        return seen || changed ? Outcome.Changed : Outcome.Handled;
    }

    private Outcome OnCollisionAlertsStatus(DeltaValue value)
    {
        if (ClosestApproachPublishers.IsCollisionAlerts(_source)) _data.MarkCollisionAlertsSeen();
        bool ageless = _seen.Kind == ObservationKind.Ageless
            || (_seen.IsUndated && _data.CollisionAlertsStatus is null);
        var sentUtc = ageless ? DateTime.MinValue : _seen.Utc;
        CollisionAlertsStatus? status = value.IsNull
            ? null
            : value.TryGetElement(out var el)
                ? CollisionAlertsStatus.Parse(el, sentUtc)
                : CollisionAlertsStatus.NotEvaluating(sentUtc);
        _data.ApplyCollisionAlertsStatus(status);
        return Outcome.Changed;
    }

    // Leg-advance flags from the course-provider plugin. Value is
    // {state, method, message} when armed, JSON null when the plugin
    // clears the alarm on exit. AutoAdvanceService edge-triggers on the
    // armed flag.
    //
    // Fail-safe: any state other than normal / cleared counts as armed,
    // and so does an object WITHOUT a state (some course-provider builds
    // omit it while active) and a bare `true` (some v3 builds). Better
    // to nuisance-fire once than miss a genuine arrival.
    //
    // Logged at Info so a helm who sees auto-advance fail can grep the
    // console for "CourseNotification" and tell plumbing (never arrives)
    // from downstream edge / cooldown logic.
    private Outcome OnCourseNotification(string path, DeltaValue value)
    {
        bool armed;
        if (value.IsObject)
        {
            armed = true;
            if (value.TryGetElement(out var ne)
                && ne.TryGetProperty("state", out var stateEl)
                && stateEl.ValueKind == JsonValueKind.String)
            {
                var state = stateEl.GetString();
                armed = !string.Equals(state, "normal", StringComparison.Ordinal)
                     && !string.Equals(state, "cleared", StringComparison.Ordinal);
            }
        }
        else
        {
            armed = value.TryGetBool(out var bare) && bare;
        }
        _logger.LogInformation("CourseNotification {Path} armed={Armed}", path, armed);
        _data.ApplyBool(path, armed);
        return Outcome.Changed;
    }
}
