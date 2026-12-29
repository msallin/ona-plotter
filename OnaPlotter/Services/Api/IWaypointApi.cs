using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>CRUD for SignalK waypoints.</summary>
public interface IWaypointApi
{
    /// <summary>All the server has. Throws <see cref="HttpRequestException"/>
    /// when they cannot be got.</summary>
    Task<ResourceList<SignalkWaypoint>> GetAllAsync(CancellationToken ct = default);

    /// <summary>Fetches one waypoint as the server holds it now. Fails
    /// with <see cref="ApiResult{T}.StatusCode"/> 404 when it does not
    /// exist; transport failures and timeouts fail without a status.</summary>
    Task<ApiResult<SignalkWaypoint>> GetAsync(string id, CancellationToken ct = default);

    /// <summary>Creates a waypoint, by PUT at its id: creating it again after an
    /// answer was lost leaves one waypoint, not two. Refused at a position that
    /// is not on the chart.</summary>
    Task<ResourceWriteResult<SignalkWaypoint>> CreateAsync(NewWaypoint waypoint, CancellationToken ct = default);

    Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Rewrites an existing waypoint in place: <paramref name="name"/>,
    /// <paramref name="description"/> (empty clears it) and
    /// <paramref name="move"/> replace the stored ones, null leaves them
    /// alone. Refused at a position that is not on the chart.
    /// <see cref="WriteOutcome.Changed"/>, with the waypoint as it is now, when
    /// it is not where the move starts from. Every other field of
    /// <paramref name="waypoint"/> as the server sent it is written back
    /// (Signal K's PUT replaces the whole resource).
    /// </summary>
    Task<ResourceWriteResult<SignalkWaypoint>> UpdateAsync(SignalkWaypoint waypoint, string? name, string? description,
        WaypointMove? move = null, CancellationToken ct = default);

    /// <summary>Rewrites a MOB waypoint in place, with whether the MOB is on;
    /// a null <paramref name="description"/> or <paramref name="mobAlarmId"/>
    /// keeps the stored one. Used by <c>MobService</c>: a cleared MOB stays as
    /// a waypoint that is not active, a history that survives reload +
    /// reconnect.</summary>
    Task<ApiResult> UpdateMobAsync(SignalkWaypoint waypoint, string name, string? description,
        bool isActive, string? mobAlarmId, CancellationToken ct = default);

    /// <summary>Idempotent create-or-update: PUT
    /// <c>/resources/waypoints/{id}</c> with the supplied id. Used
    /// by <c>MobService</c>'s offline-resilient MOB-waypoint pipeline
    /// so a network outage at the moment the helm hits MOB doesn't
    /// permanently lose the chart pin: the client-generated id makes
    /// every retry overwrite the same resource instead of creating a
    /// new one.
    /// <para><paramref name="createdAt"/> is written as given (omitted when
    /// null), never stamped here: a retry that lands an hour after the
    /// helm raised the MOB must still carry the raise time, since the
    /// chart's elapsed counter runs from it.</para></summary>
    Task<ApiResult> PutWithIdAsync(string id, string name, double lat, double lon,
        string? description, bool? isMob, bool? isActive, string? mobAlarmId,
        DateTime? createdAt, CancellationToken ct = default);
}

/// <summary>Moves a waypoint.</summary>
/// <param name="Latitude">Degrees.</param>
/// <param name="Longitude">Degrees.</param>
/// <param name="From">Where the helm knows it to be, null for nowhere. More than
/// one after a save without an answer: it may be at the place that sent, too.
/// At any other place another client put it, and the move is refused. It is
/// looked at just before the write, and the server writes without conditions:
/// of two moves at the same moment the later one stands.</param>
public sealed record WaypointMove(double Latitude, double Longitude, IReadOnlyList<(double Lat, double Lon)?> From);

/// <summary>A waypoint to create.</summary>
/// <param name="Id">Its id on the server: <see cref="ResourceId.New"/>.</param>
/// <param name="Name">The name.</param>
/// <param name="Latitude">Degrees.</param>
/// <param name="Longitude">Degrees.</param>
/// <param name="Description">The description, if any.</param>
public sealed record NewWaypoint(string Id, string Name, double Latitude, double Longitude, string? Description = null);
