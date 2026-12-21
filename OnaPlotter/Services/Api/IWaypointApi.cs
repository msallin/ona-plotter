using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>CRUD for SignalK waypoints.</summary>
public interface IWaypointApi
{
    Task<List<SignalkWaypoint>> GetAllAsync(CancellationToken ct = default);

    /// <summary>Fetches one waypoint as the server holds it now. Fails
    /// with <see cref="ApiResult{T}.StatusCode"/> 404 when it does not
    /// exist; transport failures and timeouts fail without a status.</summary>
    Task<ApiResult<SignalkWaypoint>> GetAsync(string id, CancellationToken ct = default);

    /// <summary>Creates a waypoint; <see cref="ApiResult{T}.Value"/>
    /// is the server-assigned id on success.</summary>
    Task<ApiResult<string>> CreateAsync(string name, double lat, double lon, string? description = null, CancellationToken ct = default);

    /// <summary>Create overload with MOB metadata. Used by
    /// <c>MobService.RaiseAsync</c> to pin a Man-Overboard
    /// waypoint with <c>isMob: true</c>, <c>isActive: true</c>, and
    /// the SignalK notification id (<c>mobAlarmId</c>) so any
    /// plotter observing the corresponding <c>notifications.mob.X</c>
    /// delta can correlate it with this waypoint. Non-MOB callers
    /// use the simpler 4-arg overload above.</summary>
    Task<ApiResult<string>> CreateAsync(string name, double lat, double lon,
        string? description, bool? isMob, bool? isActive, string? mobAlarmId,
        CancellationToken ct = default);

    Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Rewrites an existing waypoint in place: <paramref name="name"/> and
    /// <paramref name="description"/> (null or empty clears it) replace
    /// the stored ones, every other field of <paramref name="waypoint"/>
    /// as the server sent it is written back (Signal K's PUT replaces the
    /// whole resource). A rename passes the waypoint's own
    /// <see cref="SignalkWaypoint.Description"/>.
    /// </summary>
    Task<ApiResult> UpdateAsync(SignalkWaypoint waypoint, string name, string? description, CancellationToken ct = default);

    /// <summary>Update overload that also writes MOB metadata (a null flag
    /// keeps the stored one). Used by <c>MobService.ClearAsync</c> to
    /// flip <c>isActive: false</c> without deleting the waypoint - the
    /// helm gets a persistent MOB history that survives reload +
    /// reconnect.</summary>
    Task<ApiResult> UpdateAsync(SignalkWaypoint waypoint, string name, string? description,
        bool? isMob, bool? isActive, string? mobAlarmId, CancellationToken ct = default);

    /// <summary>Idempotent create-or-update: PUT
    /// <c>/resources/waypoints/{id}</c> with the supplied id. Used
    /// by <c>MobService</c>'s offline-resilient MOB-waypoint pipeline
    /// so a network outage at the moment the helm hits MOB doesn't
    /// permanently lose the chart pin: the client-generated id makes
    /// every retry overwrite the same resource instead of creating a
    /// new one (POST <c>/resources/waypoints</c> would mint a fresh
    /// id per retry, leaving duplicate pins after each reconnect).
    /// Same body shape as the MOB-aware
    /// <see cref="CreateAsync(string, double, double, string?, bool?, bool?, string?, CancellationToken)"/>
    /// so the metadata round-trips identically.
    /// <para><paramref name="createdAt"/> is written as given (omitted when
    /// null), never stamped here: a retry that lands an hour after the
    /// helm raised the MOB must still carry the raise time, since the
    /// chart's elapsed counter runs from it.</para></summary>
    Task<ApiResult> PutWithIdAsync(string id, string name, double lat, double lon,
        string? description, bool? isMob, bool? isActive, string? mobAlarmId,
        DateTime? createdAt, CancellationToken ct = default);
}
