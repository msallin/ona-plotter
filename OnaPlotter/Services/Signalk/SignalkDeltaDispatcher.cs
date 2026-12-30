using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// Turns one WebSocket frame into store updates. Owns the self-vessel
/// identity (needed to tell own-boat deltas from AIS traffic) and picks
/// the handler per delta:
/// <list type="bullet">
/// <item><c>resources.&lt;type&gt;.&lt;id&gt;</c> paths, any context:
///   <see cref="OnResourceDelta"/>.</item>
/// <item>Self context (empty, <c>vessels.self</c> or the resolved URN):
///   <see cref="SelfDeltaHandler"/>, which forwards radar controls,
///   radar targets and server notifications.</item>
/// <item><c>atons.*</c> and <c>shore.basestations.*</c>:
///   <see cref="AtonDeltaHandler"/>.</item>
/// <item>Any other context: <see cref="AisDeltaHandler"/>, which of
///   <c>sar.*</c> takes the distress beacons only.</item>
/// </list>
/// Transport concerns (socket, reconnect, staleness, raw-frame fan-out)
/// stay in <see cref="SignalkClient"/>.
/// </summary>
internal sealed class SignalkDeltaDispatcher
{
    /// <summary>"self" key as a UTF-8 literal. Frames are scanned for it
    /// only until the self context resolves.</summary>
    private static readonly byte[] SelfKeyUtf8 = "\"self\""u8.ToArray();

    /// <summary>"timestamp" key as a UTF-8 literal; a hello carries the
    /// server's clock reading under it.</summary>
    private static readonly byte[] TimestampKeyUtf8 = "\"timestamp\""u8.ToArray();

    /// <summary>Reusable Null-kind element for resource deletes. Sourced
    /// from a never-disposed document (the same pattern System.Text.Json
    /// uses for sentinel elements) so a delete costs no Parse + Clone.</summary>
    private static readonly JsonElement NullJsonElement = JsonDocument.Parse("null").RootElement;

    private readonly AisStore _ais;
    private readonly NavigationData _data;
    private readonly SelfDeltaHandler _self;
    private readonly ServerClockWatch _serverClock;
    private readonly Action _onHelloWrong;
    private readonly AisDeltaHandler _aisHandler;
    private readonly AtonDeltaHandler _atons;
    private readonly ServerNotificationDeltaHandler _notifications;
    private readonly OwnTrackRecorder _track;
    private readonly RadarStateStore _radarState;
    private readonly ILogger _logger;
    private string _selfContext = "";
    // The last name of each kind told for this vessel at this address: it can
    // go by the one or the other.
    private string? _lastMmsi;
    private string? _lastUuid;

    /// <param name="onHelloWrong">The last hello doesn't tell the server's
    /// time (<see cref="ServerClockWatch"/>): it is needed anew.</param>
    public SignalkDeltaDispatcher(NavigationData data, TrackBuffer track, AisStore ais,
        AtonStore atons, ServerNotificationStore serverNotifications, RadarStateStore radarState,
        TimeProvider time, ILogger logger, Action onHelloWrong)
    {
        _ais = ais;
        _data = data;
        _radarState = radarState;
        _logger = logger;
        _aisHandler = new AisDeltaHandler(ais);
        _serverClock = new ServerClockWatch(time, onHelloWrong);
        _onHelloWrong = onHelloWrong;
        _atons = new AtonDeltaHandler(atons, ais.ServerTime);
        _notifications = new ServerNotificationDeltaHandler(serverNotifications, time);
        _self = new SelfDeltaHandler(data, _aisHandler, new RadarControlDeltaHandler(radarState),
            _notifications, ais.ServerTime, _serverClock, logger);
        _track = new OwnTrackRecorder(data, track, time);
    }

    /// <summary>
    /// Raised for every <c>resources.&lt;type&gt;.&lt;id&gt;</c> value. Args
    /// are (type, id, value): type is "routes" / "waypoints" / "notes" /
    /// "regions"; id is everything after the type segment (urn-form ids
    /// keep their colons and dots); value is the full resource document
    /// on create / update and a <c>ValueKind == Null</c> element on
    /// delete.
    /// </summary>
    public event Action<string, string, JsonElement>? OnResourceDelta;

    /// <summary>What takes own vessel's notifications, for those that are read
    /// over REST.</summary>
    public ServerNotificationDeltaHandler Notifications => _notifications;

    /// <inheritdoc cref="ISignalkClient.OwnIdentity"/>
    public VesselIdentity OwnIdentity => new(_self.OwnName, OwnMmsi ?? _self.ToldMmsi, _self.OwnCallsign);

    /// <inheritdoc cref="SelfDeltaHandler.SeedIdentity"/>
    public void SeedOwnIdentity(VesselIdentity identity) => _self.SeedIdentity(identity);

    /// <summary>Own-boat VHF callsign, see <see cref="SelfDeltaHandler.OwnCallsign"/>.</summary>
    public string? OwnCallsign => _self.OwnCallsign;

    /// <summary>MMSI from the self URN; null until the server identifies
    /// us or when the URN carries no mmsi segment.</summary>
    public string? OwnMmsi { get; private set; }

    // The MMSI is read on every tick, so it is taken from the context once.
    private void StoreSelfContext(string context)
    {
        _selfContext = context;
        OwnMmsi = context.Length == 0 ? null : Mmsi.Of(context);
    }

    /// <summary>
    /// Parses and routes one frame. Returns true when own-boat navigation
    /// state (or the server notification set) changed, i.e. when the
    /// caller should raise its data-changed event. A hello frame (no
    /// <c>updates</c>) only feeds the self-context detection.
    /// Malformed JSON throws <see cref="JsonException"/>; the caller
    /// decides how to survive it.
    /// </summary>
    public bool Dispatch(ReadOnlySpan<byte> utf8Bytes)
    {
        var delta = JsonSerializer.Deserialize(utf8Bytes, OnaJsonContext.Default.SignalkDelta);

        if (delta?.Updates is null)
        {
            // Hello frame, once per connection:
            // {"name":..., "version":..., "self":"vessels.urn:...",
            //  "timestamp":"2025-01-01T12:00:00.000Z"}.
            // Both are read on every hello: another boat can answer at the
            // same address, and its values follow at once under its own
            // name; the timestamp refreshes the server clock offset.
            bool wantSelf = utf8Bytes.IndexOf(SelfKeyUtf8) >= 0;
            bool hasTimestamp = utf8Bytes.IndexOf(TimestampKeyUtf8) >= 0;
            if (wantSelf || hasTimestamp)
            {
                using var doc = JsonDocument.Parse(utf8Bytes.ToArray());
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;
                if (wantSelf && root.TryGetProperty("self", out var selfProp)
                    && selfProp.ValueKind == JsonValueKind.String)
                {
                    SetSelfContext(selfProp.GetString());
                }
                // "version" tells a hello from a PUT reply or other
                // update-less frame that might carry its own timestamp.
                if (hasTimestamp && root.TryGetProperty("version", out _)
                    && root.TryGetProperty("timestamp", out var tsProp)
                    && tsProp.ValueKind == JsonValueKind.String
                    && SignalkTimestamp.TryParseUtc(tsProp.GetString(), out var serverNow))
                {
                    // One that waited through a sleep tells the time
                    // before it.
                    if (_data.IsBacklog) _onHelloWrong();
                    else _serverClock.Measured(_ais.ObserveServerTime(serverNow));
                }
            }
            return false;
        }

        // Resource paths are self-describing whatever context the server
        // stamps on them, so they're scanned before context routing.
        DispatchResourceUpdates(delta);

        if (IsSelfContext(delta.Context))
        {
            if (!_self.Apply(delta)) return false;
            _track.OnSelfDataChanged();
            return true;
        }
        if (AtonDeltaHandler.IsAtonContext(delta.Context))
            _atons.Apply(delta);
        else
            _aisHandler.Apply(delta);
        return false;
    }

    /// <summary>
    /// Normalises the self identifier from the hello frame or the REST
    /// seed and retro-evicts that vessel from <see cref="AisStore"/>.
    /// Servers supply it as "vessels.urn:mrn:imo:mmsi:..." or bare
    /// "urn:mrn:imo:mmsi:..."; the prefixed form is stored so it
    /// compares equal to delta contexts; a blank one says nothing. With
    /// another vessel goes what earlier connections told of the last one
    /// (callsign, draft, variation, tide); what the running connection told
    /// stays, as the identity can come after the first values.
    /// <para>The anchor watch stays while the server only names the vessel in
    /// another form (none, a uuid, an MMSI), and goes when two MMSIs or two
    /// uuids prove another one.</para>
    /// </summary>
    /// <param name="raw">Null when the connection is to another address: the
    /// vessel isn't known then, the last one may show as AIS traffic, and
    /// nothing of the last server stays, its anchor watch included.</param>
    public void SetSelfContext(string? raw)
    {
        if (raw is null)
        {
            _ais.Readmit(_selfContext);
            StoreSelfContext("");
            _lastMmsi = _lastUuid = null;
            _self.ForgetVessel();
            _data.ForgetLastAnchor();
            return;
        }
        if (string.IsNullOrWhiteSpace(raw)) return;
        var context = raw.StartsWith("vessels.", StringComparison.Ordinal)
            ? raw
            : "vessels." + raw;
        if (_selfContext != "" && _selfContext != context) _self.ForgetVessel();
        StoreSelfContext(context);
        var (mmsi, uuid) = (OwnMmsi, UuidOf(context));
        if (IsAnother(_lastMmsi, mmsi) || IsAnother(_lastUuid, uuid))
        {
            _data.ForgetLastAnchor();
            _lastMmsi = _lastUuid = null;
        }
        _lastMmsi = mmsi ?? _lastMmsi;
        _lastUuid = uuid ?? _lastUuid;
        _logger.LogInformation("Self context: {Self}", _selfContext);

        // An AIS delta for this context may have arrived before we knew
        // who we are; remove own-boat from the AIS list and blocklist it.
        _ais.Evict(_selfContext);
    }

    private static bool IsAnother(string? last, string? now) => last is not null && now is not null && last != now;

    // "vessels.urn:mrn:signalk:uuid:1a2b" -> "1a2b"; null for another name.
    private static string? UuidOf(string context)
    {
        const string prefix = "signalk:uuid:";
        int at = context.IndexOf(prefix, StringComparison.Ordinal);
        return at < 0 ? null : context[(at + prefix.Length)..];
    }

    /// <summary>Own-boat data may arrive before the self context
    /// resolves, or only in URN form; all three shapes count as self:
    /// empty, <c>vessels.self</c>, and the resolved URN.</summary>
    public bool IsSelfContext(string? context) => IsOwnVessel(context) == true;

    /// <inheritdoc cref="ISignalkClient.IsOwnVessel"/>
    public bool? IsOwnVessel(string? context)
    {
        if (string.IsNullOrEmpty(context) || context == "vessels.self") return true;
        if (string.IsNullOrEmpty(_selfContext)) return null;
        return context == _selfContext;
    }

    /// <summary>Clears state the server re-publishes on reconnect
    /// (notifications other than MOBs, AtoNs, the Collision Alerts plugin's per-target
    /// closest approach, status heartbeat and proof of presence, the tide
    /// station distance, the radars the stream covers) so
    /// nothing stale shows,
    /// or stands in for the local CPA rule, while offline.</summary>
    public void ResetOnDisconnect()
    {
        _self.EndConnection();
        _notifications.Reset();
        _atons.Reset();
        _ais.ClearServerCollisionData();
        _data.ApplyCollisionAlertsStatus(null);
        _data.ForgetCollisionAlertsSeen();
        // While offline radar changes pass unseen: the manager polls REST
        // until the resubscribe replay covers each radar again.
        _radarState.ResetCoverage();
        // The next server may not publish a distance at all (another
        // tide plugin, or a station picked by hand); signalk-tides
        // republishes it within a minute. The forecast stays: it is
        // refetched first thing on reconnect and, until then, only used
        // while it matches the published next low.
        _data.ClearTideStationDistance();
    }

    /// <summary>
    /// Re-fires each <c>resources.&lt;type&gt;.&lt;id&gt;</c> value as
    /// <see cref="OnResourceDelta"/>. The id is everything after the
    /// type segment:
    /// <code>
    /// "resources.routes.urn:mrn:signalk:uuid:1a2b" -> ("routes", "urn:mrn:signalk:uuid:1a2b")
    /// "resources.notes.n1"                         -> ("notes", "n1")
    /// "resources.routes", "resources.routes."      -> skipped
    /// </code>
    /// </summary>
    private void DispatchResourceUpdates(SignalkDelta delta)
    {
        var handler = OnResourceDelta;
        if (handler is null) return;

        foreach (var update in delta.Updates!)
        {
            if (update.Values is null) continue;
            foreach (var val in update.Values)
            {
                if (string.IsNullOrEmpty(val.Path)) continue;
                if (!val.Path.StartsWith("resources.", StringComparison.Ordinal)) continue;

                var rest = val.Path.AsSpan("resources.".Length);
                var dotIdx = rest.IndexOf('.');
                if (dotIdx <= 0 || dotIdx >= rest.Length - 1) continue;

                var type = rest[..dotIdx].ToString();
                var id = rest[(dotIdx + 1)..].ToString();

                // Resource documents arrive as Element; ToJsonElement
                // only allocates for scalar shapes a well-behaved server
                // never sends here.
                JsonElement payload = val.Value.IsNull ? NullJsonElement : val.Value.ToJsonElement();

                try { handler.Invoke(type, id, payload); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Resource delta handler threw on {Type}/{Id}", type, id);
                }
            }
        }
    }
}
