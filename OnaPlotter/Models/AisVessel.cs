using System.Text.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Models;

/// <summary>Where a tracked target originated. Kept on the target so the
/// map can render AIS and radar distinguishably and so features that only
/// apply to one source (external name lookup, buddy tagging) can be
/// skipped for the other.</summary>
public enum TargetSource
{
    /// <summary>AIS vessel, context format <c>vessels.urn:mrn:imo:mmsi:NNN</c>.</summary>
    Ais,
    /// <summary>Radar ARPA target from Mayara, synthesised context
    /// <c>radar.&lt;radarId&gt;.&lt;targetId&gt;</c>.</summary>
    Radar,
}

/// <summary>
/// Mutable state for a single tracked target: AIS vessels and radar
/// ARPA targets alike (they share the same fields the alarm pipeline
/// cares about).
/// Populated from SignalK delta updates.
/// </summary>
public sealed class AisVessel
{
    public string Context { get; }
    public TargetSource Source { get; set; } = TargetSource.Ais;
    public string? Name { get; set; }
    public string? Mmsi
    {
        get => _mmsi;
        set
        {
            _mmsi = value;
            IsDistressBeacon = AisSart.IsDistressBeacon(value, Context);
        }
    }
    private string? _mmsi;

    /// <summary>A SART, AIS-MOB or EPIRB (<see cref="AisSart.IsDistressBeacon"/>),
    /// worked out when the context or the MMSI is set so the per-push
    /// paths (harbour filter, chart payload) read a flag.</summary>
    public bool IsDistressBeacon { get; private set; }
    public string? Callsign { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public double? Heading { get; set; }
    public double? CourseOverGround { get; set; }
    public double? SpeedOverGround { get; set; }
    public string? ShipType { get; set; }

    /// <summary>
    /// SignalK <c>navigation.state</c>: a free-form-but-conventional string
    /// that an AIS-class A transmitter (or a SK plugin) publishes for the
    /// vessel's mode. Common values: <c>"moored"</c>, <c>"anchored"</c>,
    /// <c>"sailing"</c>, <c>"motoring"</c>, <c>"under way"</c>,
    /// <c>"fishing"</c>, <c>"drifting"</c>, <c>"restricted manoeuverability"</c>.
    /// Authoritative when present - the moored-vessel filter trusts it
    /// over the SOG &lt; 1 kn / 60 s heuristic, which would otherwise tag
    /// any boat ghosting under sail in light wind, or a fishing vessel
    /// jogging on station, as "moored".
    /// </summary>
    public string? NavigationState { get; set; }

    /// <summary>
    /// True when the vessel is in the captain's buddy list (populated from
    /// sbender9/signalk-buddylist-plugin, either via the REST seed at startup
    /// or the `buddy` path on the delta stream). Buddies are exempt from the
    /// CPA alarm and get a distinct icon on the map.
    /// </summary>
    public bool IsBuddy { get; set; }

    /// <summary>Length overall in metres (LOA). Published by
    /// signalk-ais-* plugins from AIS Type 5 / Type 24 static
    /// messages (computed as dimension A + dimension B). May be
    /// absent for vessels whose AIS transponder hasn't broadcast
    /// static yet, or for vessels without AIS at all (radar-only
    /// targets always have null here). Optional in the popup -
    /// the row is hidden entirely when null, never shows "--".</summary>
    public double? LengthOverallMeters { get; set; }

    /// <summary>Beam in metres. Published from AIS dimension C +
    /// dimension D. Same null-treatment as
    /// <see cref="LengthOverallMeters"/>.</summary>
    public double? BeamMeters { get; set; }

    /// <summary>
    /// Last delta-arrival time, bumped on every <see cref="Apply"/> regardless
    /// of path. Useful for diagnostics, NOT for staleness UI - some SK plugins
    /// keep emitting derived paths (distance-to-self, sensors.ais.*) for ghost
    /// vessels long after the underlying AIS transponder stopped, which would
    /// reset this clock and make a stale vessel look fresh. Use
    /// <see cref="LastAisSeen"/> for staleness decisions.
    /// </summary>
    public DateTime LastSeen { get; set; }

    /// <summary>
    /// Wall-clock instant of the most recent delta that carried genuine AIS
    /// evidence: a position fix, motion field (COG / SOG / HDG), navigation
    /// state, or AIS static data (name / MMSI / callsign / dimensions /
    /// ship-type). Falls back to delta-arrival time when the SK update has no
    /// timestamp. Drives map staleness fade, label suppression, and store
    /// pruning. Updating it on non-AIS paths (sensors.* / synthesised
    /// distance-to-self / plugin derivatives) would make ghost vessels look
    /// fresh whenever a plugin kept publishing for them, so the gate in
    /// <see cref="Apply"/> only advances this clock for paths in the
    /// AIS-evidence whitelist.
    /// </summary>
    public DateTime LastAisSeen
    {
        get => _lastSeen.Utc;
        set => _lastSeen = new Held { Utc = value };
    }
    private Held _lastSeen;
    private DateTime _undatedUtc;

    /// <summary>The server's timestamp of the newest AIS evidence.</summary>
    internal long LastSeenServerTicks => _lastSeen.ServerTicks;

    /// <summary>What a vessel without AIS evidence of known age is aged by:
    /// the latest that evidence can be from, or else when it was
    /// added.</summary>
    internal DateTime UnprovenSinceUtc => _undatedUtc == default ? CreatedUtc : _undatedUtc;

    /// <summary>
    /// Client-clock instant the current <see cref="Latitude"/> /
    /// <see cref="Longitude"/> fix was observed. Null when the position
    /// was never set through <see cref="Apply"/> (hand-built fixtures).
    /// The SK update timestamp mapped onto the client clock (so server
    /// clock skew doesn't over- or under-age the fix), or receive time
    /// when the wire carried none. MinValue when nothing tells its age.
    /// Consumed by
    /// <see cref="OnaPlotter.Utilities.AisDeadReckoning.PositionAt"/>.
    /// </summary>
    public DateTime? PositionUpdatedUtc { get; set; }

    /// <summary>Closest approach distance (metres) the server's Collision
    /// Alerts plugin last published on <c>navigation.closestApproach</c>
    /// for this target. Null when it never did, or reported none (the
    /// target diverges, is out of range or vanished).</summary>
    public double? ServerCpaMetres { get; private set; }

    /// <summary>Seconds to <see cref="ServerCpaMetres"/> at
    /// <see cref="ServerCpaUpdatedUtc"/>; same lifecycle.</summary>
    public double? ServerTcpaSeconds { get; private set; }

    /// <summary>Client-clock instant of the last
    /// <c>navigation.closestApproach</c> value carrying an approach. Null
    /// while the plugin has reported none: a null value clears it, so a
    /// target the plugin stopped judging is handed back to the local CPA
    /// rule at once rather than after a grace period. The plugin re-sends
    /// a live approach at least every 10 s.</summary>
    public DateTime? ServerCpaUpdatedUtc { get; private set; }

    /// <summary>Shortest of the last few gaps between closest-approach
    /// reports for this target, null until two have arrived in a row.
    /// Tells how often the plugin refreshes (its interval setting), so
    /// coverage can wait long enough between reports without one late
    /// report stretching it.</summary>
    public TimeSpan? ServerCpaRefreshGap => _serverCpaGaps?.Shortest;
    private RefreshGapHistory? _serverCpaGaps;

    /// <summary>Client-clock instant this entry was created. Lets the
    /// store's prune sweep skip a vessel whose first delta is still
    /// being applied.</summary>
    public DateTime CreatedUtc { get; }

    /// <summary>One-shot guard for the wire-side `buddy` delta drop
    /// log. Per-vessel field so one offender doesn't suppress the
    /// log for other contexts; first hit per vessel logs, subsequent
    /// drops are silent. Reset only on object destruction (a vessel
    /// that disappears from AIS range and re-enters gets a fresh
    /// log entry, which is what we want for forensics).</summary>
    private bool _buddyDropLogged;

    /// <summary>
    /// SignalK paths that count as "real AIS evidence" for the purpose of
    /// <see cref="LastAisSeen"/>. Anything else (sensors.*, derived chips,
    /// plugin-synthesised paths) is allowed through Apply but does NOT bump
    /// the staleness clock, so a ghost vessel that some plugin keeps
    /// publishing for is still allowed to fade out and get pruned.
    ///
    /// Mirrors the cases in <see cref="Apply"/>. When adding a new AIS-derived
    /// path there: also add it here, otherwise the path arriving in isolation
    /// won't refresh the vessel's staleness.
    /// </summary>
    private static readonly HashSet<string> AisEvidencePaths = new(StringComparer.Ordinal)
    {
        OnaPlotter.Utilities.SkPaths.Navigation.Position, "position",
        OnaPlotter.Utilities.SkPaths.Navigation.HeadingTrue,
        OnaPlotter.Utilities.SkPaths.Navigation.CourseOverGroundTrue, "course",
        OnaPlotter.Utilities.SkPaths.Navigation.SpeedOverGround, "speed",
        OnaPlotter.Utilities.SkPaths.Navigation.State,
        "name", "mmsi", "communication.callsignVhf",
        "design.aisShipType",
        "design.length", "design.length.overall",
        "design.beam",
    };

    private readonly TimeProvider _time;

    /// <summary>When a value held was observed.</summary>
    private struct Held
    {
        /// <summary>Client clock. MinValue before the first value, and for
        /// one whose age nothing tells.</summary>
        public DateTime Utc;

        /// <summary>The timestamp the server sent, 0 for none. The same
        /// again is the same observation, whatever its clock says since.</summary>
        public long ServerTicks;

        /// <summary>The highest timestamp that came so far, also one that
        /// was ignored. Only a higher one ahead of the server's time is
        /// news.</summary>
        public long HighestTicks;
    }

    private Held _heading, _course, _speed, _state, _serverCpa;
    /// <summary>Its time is <see cref="PositionUpdatedUtc"/>.</summary>
    private Held _position;

    /// <summary>System clock; <see cref="AisStore"/> passes its own.</summary>
    public AisVessel(string context) : this(context, TimeProvider.System) { }

    public AisVessel(string context, TimeProvider time)
    {
        Context = context;
        IsDistressBeacon = AisSart.IsDistressBeacon(null, context);
        _time = time;
        LastSeen = CreatedUtc = UtcNow();
        // Default MinValue so the FIRST AIS-evidence delta always sets
        // the clock, even if its wire timestamp is in the past (typical:
        // ~hundreds of ms of network + SK-server lag). A `now` default
        // combined with the monotonic-max gate in Apply would reject
        // every wire timestamp behind the clock and pin staleness to
        // construction time, which is wrong. A vessel that never receives
        // an AIS-evidence delta stays at MinValue and gets pruned, which
        // is the desired behaviour for plugin-only synthetic contexts.
        LastAisSeen = DateTime.MinValue;
    }

    /// <summary>
    /// Applies a SignalK path/value pair. Returns true if the value was recognized.
    /// </summary>
    /// <param name="path">SK path of the value being applied.</param>
    /// <param name="rawValue">Value payload.</param>
    /// <param name="observedUtc">Client-clock instant the value was observed;
    /// null for now.</param>
    public bool Apply(string path, DeltaValue rawValue, DateTime? observedUtc = null) =>
        Apply(path, rawValue, new Observation(observedUtc ?? UtcNow()));

    /// <summary>
    /// Applies a SignalK path/value pair. Returns true if the value was recognized.
    /// </summary>
    /// <param name="path">SK path of the value being applied.</param>
    /// <param name="rawValue">Value payload.</param>
    /// <param name="seen">When the value was observed. Source of truth for
    /// <see cref="LastAisSeen"/> and <see cref="PositionUpdatedUtc"/>, so a
    /// cached value replayed on reconnect or by the REST seed keeps its real
    /// age.</param>
    public bool Apply(string path, DeltaValue rawValue, in Observation seen)
    {
        LastSeen = UtcNow();

        // Only advance the staleness clock when this delta carries actual AIS
        // evidence (see AisEvidencePaths). The empty-path identity-object
        // branch below recurses through Apply for each sub-key, so leaves of
        // that recursion hit this gate independently and the parent doesn't
        // need to whitelist itself.
        //
        // Monotonic max: SK servers in the wild emit AIS static fields as
        // SEPARATE deltas (name, mmsi, callsign each with their own update
        // timestamp) and the wall-clock order isn't guaranteed - a republish
        // of mmsi can carry an older timestamp than the most recent name.
        // We want the staleness clock to track "the latest moment we have
        // AIS evidence", so we only advance forward; an older-timestamped
        // delta on a different field can't drag the clock backward.
        //
        // A timestamp that tells no age is evidence only once the
        // value it came with is known to be newer (IsNewSighting).
        if (AisEvidencePaths.Contains(path))
        {
            if (!seen.IsUndated) IsInOrder(ref _lastSeen, seen);
            else if (seen.Utc > _undatedUtc) _undatedUtc = seen.Utc;
        }

        // Empty-path deltas carry an object payload that's a partial vessel
        // identity snapshot, e.g. { name: "SALTY BREEZE", mmsi: "211...",
        // communication: { callsignVhf: "..." } }. SK servers emit this
        // when AIS message type 5 (static data) arrives for a vessel whose
        // identity hasn't been published as separate per-path deltas. Flatten
        // and recurse so names / MMSIs show up without waiting for a
        // separate delta that may never come.
        if (path.Length == 0 && rawValue.TryGetElement(out var identityEl)
            && identityEl.ValueKind == JsonValueKind.Object)
        {
            return FlattenAndApply("", identityEl, depth: 0, seen);
        }

        switch (path)
        {
            // AIS uses the full SignalK path names; Mayara radar targets use
            // the short leaf names (position / course / speed) under their
            // own radars.*.targets.* subtree. Accept both for the same fields
            // so every consumer downstream sees a uniform target shape.
            case OnaPlotter.Utilities.SkPaths.Navigation.Position:
            case "position":
                if (rawValue.TryGetLatLon(out var lat, out var lon))
                {
                    // An older fix would move the target back along its track.
                    _position.Utc = PositionUpdatedUtc ?? default;
                    if (!IsNewSighting(ref _position, seen)) return false;
                    Latitude = lat;
                    Longitude = lon;
                    PositionUpdatedUtc = _position.Utc;
                    return true;
                }
                return false;

            case OnaPlotter.Utilities.SkPaths.Navigation.HeadingTrue:
                {
                    if (!IsNewSighting(ref _heading, seen)) return false;
                    bool had = Heading is not null;
                    Heading = ToDouble(rawValue);
                    return had || Heading is not null;
                }

            case OnaPlotter.Utilities.SkPaths.Navigation.CourseOverGroundTrue:
            case "course":
                {
                    if (!IsNewSighting(ref _course, seen)) return false;
                    bool had = CourseOverGround is not null;
                    CourseOverGround = ToDouble(rawValue);
                    return had || CourseOverGround is not null;
                }

            case OnaPlotter.Utilities.SkPaths.Navigation.SpeedOverGround:
            case "speed":
                {
                    if (!IsNewSighting(ref _speed, seen)) return false;
                    bool had = SpeedOverGround is not null;
                    SpeedOverGround = ToDouble(rawValue);
                    return had || SpeedOverGround is not null;
                }

            case OnaPlotter.Utilities.SkPaths.Navigation.State:
                {
                    // Lowercase and trim for stable matching downstream
                    // (MooredVesselTracker compares against fixed lower-
                    // case strings). SK servers vary on capitalisation.
                    var parsed = TryGetString(rawValue);
                    if (parsed is null || !IsNewSighting(ref _state, seen)) return false;
                    NavigationState = parsed.Trim().ToLowerInvariant();
                    return true;
                }

            case OnaPlotter.Utilities.SkPaths.Navigation.ClosestApproach:
                // Collision Alerts plugin. Not AIS evidence: the plugin
                // keeps judging a target for a while after its transponder
                // goes quiet, which must not keep a dead target alive.
                //   { distance: 778, timeTo: 360 } -> 778 m in 360 s
                //   null                           -> no approach ahead
                if (rawValue.IsNull)
                {
                    if (!IsInOrder(ref _serverCpa, seen)) return false;
                    var withdrawn = _serverCpa;
                    bool had = ClearServerCpa();
                    _serverCpa = withdrawn;
                    return had;
                }
                if (rawValue.TryGetElement(out var caEl)
                    && caEl.ValueKind == JsonValueKind.Object
                    && TryGetFinite(caEl, "distance") is { } caDistance
                    && TryGetFinite(caEl, "timeTo") is { } caTime)
                {
                    if (!IsInOrder(ref _serverCpa, seen)) return false;
                    // No gap from one of unknown age.
                    if (ServerCpaUpdatedUtc is { } prior && prior != default && _serverCpa.Utc > prior)
                        (_serverCpaGaps ??= new()).Add(_serverCpa.Utc - prior);
                    ServerCpaMetres = caDistance;
                    ServerTcpaSeconds = caTime;
                    ServerCpaUpdatedUtc = _serverCpa.Utc;
                    return true;
                }
                return false;

            case "name":
                {
                    var parsed = TryGetString(rawValue);
                    // null AND empty/whitespace must NOT overwrite a good
                    // name. SK servers in the wild occasionally republish
                    // identity with name="" (non-null, so a plain null
                    // check lets it through), which would knock the resolved displayName back to
                    // the MMSI fallback and leave the on-chart label stuck
                    // on the number. Treat blank as no-op.
                    if (string.IsNullOrWhiteSpace(parsed)) return false;
                    Name = parsed;
                    return true;
                }

            case "mmsi":
                {
                    var parsed = TryGetString(rawValue);
                    if (string.IsNullOrWhiteSpace(parsed)) return false;
                    Mmsi = parsed;
                    return true;
                }

            case "communication.callsignVhf":
                {
                    var parsed = TryGetString(rawValue);
                    if (string.IsNullOrWhiteSpace(parsed)) return false;
                    Callsign = parsed;
                    return true;
                }

            case "design.aisShipType":
                // Expected shapes:
                //   { id: 36, name: "Sailing" }   -> ShipType = "Sailing"
                //   { id: 60 }                    -> name absent; skip
                //                                    (stringifying the JSON would put
                //                                    e.g. '{"id":60}' on the HUD -
                //                                    worse than keeping the existing
                //                                    value).
                //   "Sailing"                     -> plain string
                //   number (enum id only)         -> no human label; skip
                if (rawValue.TryGetElement(out var typeEl)
                    && typeEl.ValueKind == JsonValueKind.Object
                    && typeEl.TryGetProperty("name", out var n)
                    && n.ValueKind == JsonValueKind.String)
                {
                    ShipType = n.GetString();
                    return true;
                }
                if (rawValue.TryGetString(out var s))
                {
                    ShipType = s;
                    return true;
                }
                return false; // unrecognised shape - don't clobber with raw JSON text

            case "design.length":
                // SignalK schema shape: { overall, hull, waterline }.
                // Most AIS-derived servers populate just `overall`
                // (dim A + dim B from Type 5 / 24); some flatten to
                // a bare number. Accept both shapes so OnaPlotter
                // works against signalk-ais-tcp, signalk-n2k-ais,
                // and the rare server that hand-publishes a flat
                // length. `overall` is the canonical sub-key per
                // the SignalK schema.
                if (rawValue.TryGetElement(out var lenEl)
                    && lenEl.ValueKind == JsonValueKind.Object
                    && lenEl.TryGetProperty("overall", out var overallEl)
                    && overallEl.ValueKind == JsonValueKind.Number)
                {
                    LengthOverallMeters = overallEl.GetDouble();
                    return true;
                }
                if (rawValue.TryGetNumber(out var flatLength))
                {
                    LengthOverallMeters = flatLength;
                    return true;
                }
                return false;

            case "design.length.overall":
                // Some servers publish the leaf path directly rather
                // than the structured parent. ToDouble handles the
                // scalar number; the FlattenAndApply path may also
                // route here if a parent-object delta gets recursed.
                {
                    var d = ToDouble(rawValue);
                    if (d is null) return false;
                    LengthOverallMeters = d;
                    return true;
                }

            case "design.beam":
                // Beam is a bare scalar in the SK schema (no sub-keys).
                // Accept both number and object-with-value shapes the
                // SK servers in the wild emit.
                {
                    var d = ToDouble(rawValue);
                    if (d is not null) { BeamMeters = d; return true; }
                    return false;
                }

            case "buddy":
                // Locked to the REST seed - the wire-side `buddy` delta
                // path is intentionally dropped. Without this gate any
                // AIS context could publish `buddy: true` for itself
                // and exempt the corresponding vessel from the CPA
                // klaxon (an AIS transmitter is uniquely positioned to
                // forge its own deltas, since the SK server trusts the
                // MMSI it receives). The trusted source of truth is
                // sbender9/signalk-buddylist-plugin's REST API, which
                // <see cref="OnaPlotter.Services.AisStore.UpdateBuddies"/>
                // pulls at startup and on demand. Returning false here
                // drops the delta without bumping the AisStore version.
                //
                // Observability: one-shot warn log per context the
                // first time we see the path so a hostile AIS source
                // spamming `buddy: true` leaves a trail in the SK
                // server log. Subsequent attempts on the same context
                // are silent to avoid log flooding.
                if (!_buddyDropLogged)
                {
                    _buddyDropLogged = true;
                    Console.WriteLine(
                        $"[ais] dropped wire-side `buddy` delta for {Context}" +
                        $" (REST seed only; further drops on this context silent)");
                }
                return false;

            default:
                return false;
        }
    }

    /// <summary>Forgets the Collision Alerts plugin's closest approach,
    /// as when it reports none or the connection to the server drops.
    /// Returns true when there was one.</summary>
    public bool ClearServerCpa()
    {
        bool had = ServerCpaUpdatedUtc is not null;
        ServerCpaMetres = ServerTcpaSeconds = null;
        ServerCpaUpdatedUtc = null;
        _serverCpa = default;
        _serverCpaGaps?.Clear();
        return had;
    }

    /// <summary>
    /// Extracts MMSI from a context string like "vessels.urn:mrn:imo:mmsi:211234567".
    /// </summary>
    public static string? ExtractMmsi(string context)
    {
        // Example: "vessels.urn:mrn:imo:mmsi:211234567"
        const string prefix = "mmsi:";
        int idx = context.IndexOf(prefix, StringComparison.Ordinal);
        if (idx < 0) return null;
        return context[(idx + prefix.Length)..];
    }

    /// <summary>True when a value may replace the one <paramref name="held"/>,
    /// which then takes its time. False for an older one: a REST snapshot, a
    /// reconnect replay or a second receiver's late report racing the live
    /// deltas. The time of arrival is all that tells about a value without a
    /// timestamp, so it counts as newest, and holds off a source with one
    /// for as long as that one's data is old on arrival.</summary>
    private bool IsInOrder(ref Held held, in Observation seen)
    {
        if (seen.IsReplayOf(held.ServerTicks))
        {
            if (seen.ServerTicks != held.ServerTicks) return false;
            // The same once more, so no newer than it was. It reads older
            // when a clock was set since, and nothing tells whose. One of
            // unknown age has one once the server told its time again.
            if (seen.Utc < held.Utc || (held.Utc == default && !seen.IsUndated)) held.Utc = seen.Utc;
            return true;
        }
        long highest = held.HighestTicks;
        held.HighestTicks = Math.Max(highest, seen.ServerTicks);
        if (seen.IsUndated
            && (seen.Kind == ObservationKind.Ageless || highest == 0 || seen.ServerTicks <= highest))
        {
            // Nothing tells how old this is: no reason to give up a value of
            // known age, but all there is to show if none is held.
            if (held.Utc != default) return false;
            held.ServerTicks = seen.ServerTicks;
            return true;
        }
        if (IsSuperseded(seen.Utc, held.Utc)) return false;
        held.Utc = seen.Utc;
        held.ServerTicks = seen.ServerTicks;
        return true;
    }

    /// <summary><see cref="IsInOrder"/> for AIS evidence.</summary>
    private bool IsNewSighting(ref Held held, in Observation seen)
    {
        if (!IsInOrder(ref held, seen)) return false;
        if (seen.IsUndated && held.Utc > _lastSeen.Utc) _lastSeen = held;
        return true;
    }

    /// <summary>True when evidence of this target is newer than
    /// <paramref name="lost"/>, a report that it is gone and came late.</summary>
    /// <param name="lost">When the target was lost.</param>
    /// <param name="clockSetBack">The server's clock may have been set back
    /// between the two. A loss that reads clearly older then counts: a
    /// target still there comes back with its next report, one that is gone
    /// would stay.</param>
    public bool WasSeenAfter(in Observation lost, bool clockSetBack)
    {
        var late = lost.IsReplayOf(_lastSeen.ServerTicks) ? new TimeSpan(_lastSeen.ServerTicks - lost.ServerTicks)
            : !lost.IsUndated && IsSuperseded(lost.Utc, _lastSeen.Utc) ? _lastSeen.Utc - lost.Utc
            : TimeSpan.Zero;
        return late > TimeSpan.Zero && (!clockSetBack || late <= Observation.ClearGap);
    }

    /// <summary>True when what was observed at <paramref name="observedUtc"/>
    /// is out of date by something known since <paramref name="heldUtc"/>.
    /// A held time ahead of the clock says nothing (the client's clock was
    /// set back): it would shut out every new value until the clock caught
    /// up.</summary>
    private bool IsSuperseded(DateTime observedUtc, DateTime heldUtc) =>
        observedUtc < heldUtc && heldUtc <= UtcNow();

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    private static double? ToDouble(DeltaValue raw) =>
        raw.TryGetNumber(out var d) ? d : null;

    private static double? TryGetFinite(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el)
        && el.ValueKind == JsonValueKind.Number
        && el.TryGetDouble(out var d)
        && double.IsFinite(d)
            ? d
            : null;

    // Returns the string value if rawValue is genuinely a string; null
    // for null / undefined / non-string shapes. Used by identity fields
    // (name / mmsi / callsign) so a null-valued delta from the flatten
    // path doesn't clobber existing good data. SK servers emit
    // { name: null, mmsi: "..." } occasionally on partial identity
    // updates, which a .ToString() fallback would turn into the
    // literal string "null".
    // A numeric identity (mmsi published as 211234567) is rendered in
    // invariant round-trip form, e.g. 211234567 -> "211234567".
    private static string? TryGetString(DeltaValue raw) => raw.Kind switch
    {
        DeltaValueKind.String or DeltaValueKind.Number => raw.ToString(),
        // Null / bool / objects / arrays all fall through as null.
        _ => null,
    };

    // Max depth the identity-flattener will recurse into. SK identity
    // payloads in the wild have been observed at depth 1 (communication.
    // callsignVhf, design.aisShipType) and occasionally depth 2 (future
    // message types, rare). Beyond that is either a malformed payload
    // or a server doing something unusual; clamping avoids a crafted
    // or buggy delta driving unbounded recursion.
    private const int MaxIdentityFlattenDepth = 4;

    private bool FlattenAndApply(string prefix, JsonElement obj, int depth, in Observation seen)
    {
        if (depth > MaxIdentityFlattenDepth) return false;
        bool anyChange = false;
        foreach (var prop in obj.EnumerateObject())
        {
            string fullPath = prefix.Length == 0 ? prop.Name : $"{prefix}.{prop.Name}";
            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                // Try the full dotted path first - some leaves in the
                // switch take an object (design.aisShipType = { id, name }).
                // Then recurse so deeper-nested scalars (rare but possible)
                // also get dispatched.
                anyChange |= Apply(fullPath, prop.Value, seen);
                anyChange |= FlattenAndApply(fullPath, prop.Value, depth + 1, seen);
            }
            else
            {
                anyChange |= Apply(fullPath, prop.Value, seen);
            }
        }
        return anyChange;
    }
}
