using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>
/// Thin client for the SignalK v2 notifications REST surface
/// (<see cref="SignalKUrls.NotificationsPath"/>). Available on
/// signalk-server ≥ 2.21.0; older servers respond 404 to every call
/// and the plotter falls back to client-side dismiss only.
/// <para>
/// Three flows exposed:
/// </para>
/// <list type="number">
///   <item>
///     <term>Acknowledge</term>
///     <description>Mark a notification "I've seen this" - server
///     re-emits the delta with <c>status.acknowledged = true</c>, every
///     connected plotter drops its banner. Cross-plotter alarm sync
///     hangs off this verb.</description>
///   </item>
///   <item>
///     <term>Silence</term>
///     <description>Hush the audible portion only; the visual banner
///     stays. Maps onto helm-style "I hear it, stop the klaxon".</description>
///   </item>
///   <item>
///     <term>Raise / Clear</term>
///     <description>Publish a client-computed alarm (CPA, wind shift,
///     shallow) into the server's notification space so other plotters
///     see it.</description>
///   </item>
/// </list>
/// </summary>
public interface INotificationsApi
{
    /// <summary>Mark a notification acknowledged. Server clears the
    /// audible flags but keeps the visual; the entry stays in the
    /// active set until <see cref="ClearAsync"/> is called or the
    /// underlying condition resolves. Idempotent on the server side.</summary>
    Task<ApiResult> AcknowledgeAsync(string notificationId, CancellationToken ct = default);

    /// <summary>Silence a notification (audible only). Visual banner
    /// stays; helm still sees it.</summary>
    Task<ApiResult> SilenceAsync(string notificationId, CancellationToken ct = default);

    /// <summary>Raise a new server-side notification at the given
    /// path, given with or without <c>notifications.</c>. The server makes up a
    /// new id for every call, so raising twice leaves two alarms at the
    /// path, and adds the boat's position beside the one in
    /// <paramref name="body"/>. Returns the id on success, for
    /// a later <see cref="ClearAsync"/>.</summary>
    Task<ApiResult<string>> RaiseAsync(string path, NotificationPayload body, CancellationToken ct = default);

    /// <summary>Clear a server notification by id: the server states
    /// <c>normal</c> at its path, also when another notification there still
    /// stands. An alarm nobody clears stands until the server restarts. An id
    /// the server does not have fails with 400.</summary>
    Task<ApiResult> ClearAsync(string notificationId, CancellationToken ct = default);

    /// <summary>Raise a Man Overboard safety alarm via the dedicated
    /// <c>POST /signalk/v2/api/notifications/mob</c> endpoint.
    /// The server generates the UUID; clients cannot inject their
    /// own. Returns the server-issued id on success so the local
    /// pending entry can reconcile against the WS echo.
    /// <para>The action is distinct from <see cref="RaiseAsync"/>
    /// (the path-keyed publisher used by client-side rules):
    /// <c>/notifications/mob</c> emits a server-side
    /// <c>state: "emergency"</c> notification with
    /// <c>method: ["visual","sound"]</c> and the helm's current
    /// position attached, all without the client having to wrangle
    /// path / state / method.</para></summary>
    Task<ApiResult<string>> RaiseMobAsync(string? message, CancellationToken ct = default);

    /// <summary>The state last stated at a path of this vessel, given
    /// without <c>notifications.</c>. A cleared notification reads
    /// <c>normal</c> until the server restarts, long after it is gone from
    /// <see cref="ListActiveAsync"/>; a path never written fails with 404.
    /// Of two notifications at one path the last write shows.</summary>
    Task<ApiResult<string>> ReadStateAsync(string path, CancellationToken ct = default);

    /// <summary>GET <c>/signalk/v2/api/notifications</c>. Returns
    /// the active notification map keyed by id, of every vessel, also those
    /// that the stream does not tell of: at a path with several it states the
    /// last write only. One that ended stays listed as normal for a while. An
    /// entry that cannot be read is left out.
    /// MobService recovers from it the MOBs raised while this page was
    /// closed or without a link. The envelope shape mirrors what
    /// signalk-server actually returns from GET /notifications:
    /// each entry is a delta-style wrapper { context, path, value }
    /// where the notification payload sits under value, NOT at the
    /// top level. A flat-shape DTO would silently produce every
    /// field as null, MobService would skip every entry, and the
    /// alarm would vanish on reload because REST recovery would
    /// do nothing.</summary>
    Task<ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>> ListActiveAsync(CancellationToken ct = default);
}

/// <summary>Envelope SignalK wraps each /notifications entry in:
/// <c>{ context, path, value: { state, message, status, position,
/// data, createdAt, id } }</c>. Match the actual wire shape so the
/// deserialiser doesn't drop the whole payload onto the floor.</summary>
public sealed record ServerNotificationEnvelope(
    string? Context,
    string? Path,
    ServerNotificationDto? Value)
{
    /// <summary><c>value</c> as the server sent it, which is what a delta of
    /// the notification holds.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public System.Text.Json.JsonElement RawValue { get; init; }
}

/// <summary>
/// Wire shape for a single notification entry in the list-active
/// response. Mirrors the WS-delta value block (state / method /
/// message / location / id / status / position / data / createdAt). Only the fields
/// the MOB pipeline actually consumes are typed; extra fields the
/// server may add stay un-bound.
/// </summary>
public sealed record ServerNotificationDto(
    string? Id,
    string? State,
    // For display only: one of another type costs the text, not the alarm.
    [property: System.Text.Json.Serialization.JsonConverter(typeof(OnaPlotter.Utilities.LenientStringJsonConverter))]
    string? Message,
    NotificationStatusDto? Status,
    NotificationPositionDto? Position,
    // Lenient: a MOB with a malformed createdAt is recovered without it.
    [property: System.Text.Json.Serialization.JsonConverter(typeof(OnaPlotter.Utilities.SignalkTimestampJsonConverter))]
    DateTime? CreatedAt,
    // Whatever the publisher put there.
    System.Text.Json.JsonElement? Data = null,
    // As the message.
    [property: System.Text.Json.Serialization.JsonConverter(typeof(OnaPlotter.Utilities.LenientStringJsonConverter))]
    string? Location = null)
{
    /// <summary>The <see cref="NotificationPayload.Tag"/> it was raised
    /// with.</summary>
    public string? Tag => Data?.TextOf("tag");
}

public sealed record NotificationStatusDto(
    bool Silenced,
    bool Acknowledged,
    bool CanSilence,
    bool CanAcknowledge);

/// <summary>Null coordinates: the server had no fix.</summary>
public sealed record NotificationPositionDto(
    double? Latitude,
    double? Longitude);

/// <summary>
/// What <see cref="INotificationsApi.RaiseAsync"/> raises. It is not
/// serialised: <c>NotificationsApi</c> writes the names of the wire itself,
/// so a new member has to be added there too.
/// </summary>
/// <param name="State">SignalK state vocab: <c>emergency</c> /
/// <c>alarm</c> / <c>warn</c> / <c>alert</c>. Lowercase. The server
/// maps these to severity classes server-side; the plotter's own
/// MapSeverity uses the same buckets, so a notification round-tripped
/// through the server lands in the same banner colour.</param>
/// <param name="Method">Delivery channels: <c>visual</c> and / or
/// <c>sound</c>. Empty array = silent visual only.</param>
/// <param name="Message">Helm-readable message body. Long enough to
/// say what's wrong, short enough to fit in a banner.</param>
/// <param name="Position">Where it happened, sent as
/// <c>data.position</c>. Null: not sent.</param>
/// <param name="Tag">Sent as <c>data.tag</c>. The server returns <c>data</c>
/// as it was sent, so <see cref="ServerNotificationDto.Tag"/> finds the
/// notification of a raise whose answer, and with it the id, was
/// lost.</param>
public sealed record NotificationPayload(
    string State,
    IReadOnlyList<string> Method,
    string Message,
    NotificationPositionDto? Position = null,
    string? Tag = null);
