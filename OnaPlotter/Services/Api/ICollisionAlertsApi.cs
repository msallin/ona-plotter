namespace OnaPlotter.Services.Api;

/// <summary>
/// Thin client for the Signal K Collision Alerts plugin's PUT handler on
/// <c>navigation.collisionAlerts.paused</c>. The plugin resumes by itself
/// after its configured pause, so a pause that is never undone cannot
/// leave the alarms off for good.
/// </summary>
public interface ICollisionAlertsApi
{
    /// <summary>PUT <c>{value: 1}</c> (pause) or <c>{value: 0}</c>
    /// (resume). Needs a login with write access; a failure leaves the
    /// plugin's alarms as they were, unless its outcome is unknown
    /// (<see cref="ApiResult.IsOutcomeUnknown"/>).</summary>
    Task<ApiResult> SetPausedAsync(bool paused, CancellationToken ct = default);
}
