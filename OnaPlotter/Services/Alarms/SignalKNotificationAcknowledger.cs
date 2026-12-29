using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// SignalK v2 implementation of <see cref="IAlarmAcknowledger"/>.
/// Built by <see cref="For"/> from a server notification's id and its <c>status.canAcknowledge</c>
/// / <c>status.canSilence</c> flags. Encapsulates the v2 REST calls so
/// neither <see cref="AlarmInfo"/> nor <see cref="AlarmManager"/> need
/// to know about notification ids or HTTP.
/// <para>
/// Both actions are fire-and-forget from the manager: the local banner
/// has already changed, so a failed request never rolls the UI back.
/// Results go to <see cref="NotificationActionMonitor"/>, which decides
/// whether the helm needs a toast (no write permission, management off)
/// or the failure only belongs in the server log.
/// </para>
/// <para>
/// The rule rebuilds one of these per notification on every evaluation
/// tick. Value equality on (api, monitor, id, flags) keeps equal
/// <see cref="AlarmInfo"/> records equal, so the manager's
/// existing-vs-new comparison doesn't churn.
/// </para>
/// </summary>
public sealed record SignalKNotificationAcknowledger : IAlarmAcknowledger
{
    private readonly INotificationsApi _api;
    private readonly NotificationActionMonitor _monitor;
    private readonly string _id;

    public SignalKNotificationAcknowledger(
        INotificationsApi api, NotificationActionMonitor monitor, string id,
        bool canAcknowledge, bool canSilence)
    {
        _api = api;
        _monitor = monitor;
        _id = id;
        CanAcknowledge = canAcknowledge;
        CanSilence = canSilence;
    }

    /// <summary>The handle for a server notification: only when the server
    /// gave an id to address and manages notifications. The flags mirror the
    /// server's status block, and a missing block means "can't tell", so both
    /// actions stay local. Emergencies are never silenceable.</summary>
    public static SignalKNotificationAcknowledger? For(ServerNotification n, INotificationsApi api,
        NotificationActionMonitor monitor)
    {
        if (n.Id is not string id || !monitor.ServerManagesNotifications) return null;
        return new SignalKNotificationAcknowledger(
            api, monitor, id,
            canAcknowledge: n.Status?.CanAcknowledge ?? false,
            canSilence: (n.Status?.CanSilence ?? false) && !n.IsEmergency);
    }

    public bool CanAcknowledge { get; }

    public bool CanSilence { get; }

    /// <summary>Server-assigned notification id.</summary>
    public string Id => _id;

    public Task AcknowledgeAsync() =>
        SendAsync(NotificationAction.Acknowledge, () => _api.AcknowledgeAsync(_id));

    public Task SilenceAsync() =>
        SendAsync(NotificationAction.Silence, () => _api.SilenceAsync(_id));

    private async Task SendAsync(NotificationAction action, Func<Task<ApiResult>> call)
    {
        try
        {
            _monitor.Report(action, _id, await call());
        }
        catch (Exception ex)
        {
            // NotificationsApi already turns timeouts into ApiResult.Fail.
            // Anything that still throws would otherwise end up as an
            // unobserved task exception, because the caller discards
            // the task.
            _monitor.ReportException(action, _id, ex);
        }
    }

    public bool Equals(SignalKNotificationAcknowledger? other) =>
        other is not null
        && ReferenceEquals(_api, other._api)
        && ReferenceEquals(_monitor, other._monitor)
        && _id == other._id
        && CanAcknowledge == other.CanAcknowledge
        && CanSilence == other.CanSilence;

    public override int GetHashCode() =>
        HashCode.Combine(
            System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_api),
            _id, CanAcknowledge, CanSilence);
}
