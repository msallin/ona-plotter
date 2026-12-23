namespace OnaPlotter.Services.Mob;

/// <summary>
/// Local-first MOB pipeline. Provides immediate visual + audible
/// confirmation when the helm taps the MOB button - the alarm
/// banner, chart marker and chime fire on the synthetic local
/// notification while the REST POST happens in the background and
/// retries until the server confirms. The server's WS echo
/// reconciles in place, never producing a duplicate.
/// <para>
/// Contract for callers (Map.razor + the alarm banner buttons):
/// <list type="bullet">
///   <item><see cref="RaiseAsync"/> on a new MOB.</item>
///   <item><see cref="ClearAsync"/> on a single MOB by id.</item>
///   <item><see cref="ClearAllAsync"/> on the bar-button two-tap clear
///   (clears every active MOB, cancels in-flight pending raises).</item>
///   <item><see cref="InitializeAsync"/> at startup - replays the
///   pending-raise queue from localStorage and pulls the active
///   notification list from the server so any MOB raised pre-
///   reload is recovered.</item>
/// </list>
/// </para>
/// <para>Acknowledge is intentionally NOT on this interface: a SK v2
/// emergency notification keeps state="emergency" through ack and
/// just drops "sound" from method, so the existing
/// <see cref="OnaPlotter.Services.Alarms.SignalKNotificationAcknowledger"/>
/// path (POST /id/acknowledge -&gt; WS echo updates the store) is
/// already correct for MOB. A MOB-specific Ack would have had to
/// bypass that pipeline and would have dropped the visual banner
/// the spec requires to stay up after ack. Routes through the
/// generic alarm-banner Acknowledge button.</para>
/// </summary>
public interface IMobService
{
    /// <summary>Raise a MOB. Synthesises a local notification
    /// matching the SK v2 wire shape and queues a background POST
    /// at its path, <c>notifications.mob.&lt;localId&gt;</c>. The
    /// server's entry replaces it in place. Local-first: the helm sees
    /// the alarm + chart marker even when the network is down, and is
    /// told once when the server does not have the MOB yet.</summary>
    /// <param name="message">Helm-readable banner copy. Defaults
    /// to "Person Overboard!" when null.</param>
    /// <param name="latitude">Helm-side fix at trigger time. Null
    /// when the GPS hasn't reported yet - the synthetic entry
    /// goes out without a position.</param>
    /// <param name="longitude">Companion to <paramref name="latitude"/>.</param>
    /// <returns>The local UUID. Used by tests + diagnostics.</returns>
    Task<string> RaiseAsync(string? message, double? latitude, double? longitude, CancellationToken ct = default);

    /// <summary>Clear the MOB whose path ends in <paramref name="id"/>.
    /// Stops a raise that is still being sent, takes the MOB off this
    /// plotter at once, and deletes every alarm at its path on the
    /// server in the background until the server confirms. The helm is
    /// told once when that fails, or when the server does not let the
    /// alarm be cleared. Idempotent.</summary>
    Task ClearAsync(string id, CancellationToken ct = default);

    /// <summary>Clear every active MOB. Used by the bar-button
    /// two-tap clear; the alarm-banner per-entry Clear path uses
    /// <see cref="ClearAsync"/> directly. Cancels every in-flight
    /// pending retry first so a still-syncing raise can't resurrect
    /// after the helm cleared it.</summary>
    Task ClearAllAsync(CancellationToken ct = default);

    /// <summary>Two-phase init: load any persisted pending MOB raises
    /// from localStorage + spawn their retry-loop tasks (session-init,
    /// runs exactly once per service instance), then pull the server's
    /// active notification list and apply MOB entries to the local
    /// store (reconcile, repeatable). Called once from
    /// <c>SafetyBootstrap</c> at app startup; the service's internal
    /// <see cref="OnaPlotter.Services.SignalkClient.OnConnectionChanged"/>
    /// subscription re-runs only the reconcile portion on every WS
    /// reconnect edge. Safe to call repeatedly - the session-init
    /// portion is gated by an internal flag so the retry-loop tasks
    /// are never duplicated.</summary>
    Task InitializeAsync(CancellationToken ct = default);
}
