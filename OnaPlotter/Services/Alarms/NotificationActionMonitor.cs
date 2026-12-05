using Microsoft.Extensions.Logging;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Alarms;

/// <summary>The two helm actions a plotter sends for a server
/// notification it didn't raise.</summary>
public enum NotificationAction
{
    Acknowledge,
    Silence,
}

/// <summary>How a SignalK v2 acknowledge / silence response is treated.</summary>
public enum NotificationActionOutcome
{
    /// <summary>2xx.</summary>
    Ok,

    /// <summary>The server already holds the requested end state, or the
    /// notification is gone (another plotter got there first, a double
    /// tap, the 60 s GC). The local action already matches what the
    /// helm wanted.</summary>
    Benign,

    /// <summary>401 / 403: this login has no write access to
    /// <c>notifications</c> (signalk-server checks the ACL on every
    /// non-GET request).</summary>
    PermissionDenied,

    /// <summary>501: the server has notification management turned off
    /// (<c>settings.notifications.manageNotifications = false</c>), so
    /// per-id actions don't exist.</summary>
    NotManaged,

    /// <summary>Anything else: timeout, 5xx, an unrecognised 400.</summary>
    Failed,
}

/// <summary>
/// Turns acknowledge / silence results from
/// <see cref="SignalKNotificationAcknowledger"/> into helm-facing
/// feedback. The banner action has already taken effect on this plotter
/// by the time the response lands, so the only question is whether the
/// helm needs to know the other plotters didn't follow:
/// <list type="bullet">
/// <item>Permission denied: a warning toast, at most once per
/// <see cref="PermissionToastInterval"/>, so a read-only login learns
/// why dismissals don't sync without a toast on every tap.</item>
/// <item>Not managed: one toast per connection, and
/// <see cref="ServerManagesNotifications"/> flips to false so
/// <see cref="ServerNotificationsAlarmRule"/> stops offering server
/// actions it knows will fail. Reset on every reconnect because the
/// server setting can change while the plotter is away.</item>
/// <item>Benign: no output.</item>
/// <item>Failed: logged as a handled error
/// (<see cref="HandledErrorLogging"/>), which errorRelayBoot forwards to
/// the SignalK server log.</item>
/// </list>
/// </summary>
public sealed class NotificationActionMonitor : IDisposable
{
    /// <summary>Minimum gap between two permission-denied toasts.</summary>
    public static readonly TimeSpan PermissionToastInterval = TimeSpan.FromMinutes(5);

    private readonly IToastService _toasts;
    private readonly TimeProvider _time;
    private readonly ISignalkClient _signalk;
    private readonly ILogger<NotificationActionMonitor> _logger;
    private DateTimeOffset? _lastPermissionToast;

    public NotificationActionMonitor(IToastService toasts, TimeProvider time, ISignalkClient signalk,
        ILogger<NotificationActionMonitor> logger)
    {
        _toasts = toasts;
        _time = time;
        _signalk = signalk;
        _logger = logger;
        _signalk.OnConnectionChanged += HandleConnectionChanged;
    }

    /// <summary>False once the server answered 501 on this connection.</summary>
    public bool ServerManagesNotifications { get; private set; } = true;

    public void Report(NotificationAction action, string notificationId, ApiResult result)
    {
        switch (Classify(action, result))
        {
            case NotificationActionOutcome.Ok:
            case NotificationActionOutcome.Benign:
                return;
            case NotificationActionOutcome.PermissionDenied:
                var now = _time.GetUtcNow();
                if (_lastPermissionToast is { } last && now - last < PermissionToastInterval) return;
                _lastPermissionToast = now;
                _toasts.Warning(
                    $"SignalK refused to {Verb(action)} the alarm: this login can't change notifications. " +
                    "It changed on this display only.");
                return;
            case NotificationActionOutcome.NotManaged:
                if (!ServerManagesNotifications) return;
                ServerManagesNotifications = false;
                _toasts.Warning(
                    "SignalK notification management is turned off on the server. " +
                    "Dismiss and mute apply to this display only.");
                return;
            case NotificationActionOutcome.Failed:
                _logger.LogHandledError(
                    $"[notifications] {Verb(action)} {notificationId} failed " +
                    $"({result.StatusCode?.ToString() ?? "no response"}): {result.Error ?? "(no body)"}");
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(result), "unhandled outcome");
        }
    }

    /// <summary>Records an exception thrown by the transport. Callers
    /// fire and forget, so this is the only place it gets seen.</summary>
    public void ReportException(NotificationAction action, string notificationId, Exception ex) =>
        _logger.LogHandledError($"[notifications] {Verb(action)} {notificationId} threw", ex);

    /// <summary>
    /// Maps a response to an outcome. The benign 400s match the messages
    /// signalk-server throws from <c>src/api/notifications/alarm.ts</c>
    /// and <c>notificationManager.ts</c>, returned as
    /// <c>{ state: "FAILED", statusCode: 400, message }</c>:
    /// <code>
    /// acknowledge: "Alarm already acknowledged!" / "Alarm cannot be acknowledged!"
    /// silence:     "Alarm already silenced or acknowledged!" / "Alarm cannot be silenced!"
    ///              "Cannot silence Emergency Alarm!"
    /// both:        "Alarm not found!"
    /// </code>
    /// </summary>
    public static NotificationActionOutcome Classify(NotificationAction action, ApiResult result)
    {
        if (result.Success) return NotificationActionOutcome.Ok;
        switch (result.StatusCode)
        {
            case 401:
            case 403:
                return NotificationActionOutcome.PermissionDenied;
            case 501:
                return NotificationActionOutcome.NotManaged;
            case 400 when IsBenignMessage(action, result.Error):
                return NotificationActionOutcome.Benign;
            default:
                return NotificationActionOutcome.Failed;
        }
    }

    private static bool IsBenignMessage(NotificationAction action, string? message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        if (Has(message, "not found")) return true;
        return action switch
        {
            NotificationAction.Acknowledge =>
                Has(message, "already acknowledged") || Has(message, "cannot be acknowledged"),
            NotificationAction.Silence =>
                Has(message, "already silenced") || Has(message, "cannot be silenced")
                || Has(message, "cannot silence"),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
        };

        static bool Has(string s, string part) => s.Contains(part, StringComparison.OrdinalIgnoreCase);
    }

    private static string Verb(NotificationAction action) => action switch
    {
        NotificationAction.Acknowledge => "acknowledge",
        NotificationAction.Silence => "silence",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    private void HandleConnectionChanged()
    {
        if (_signalk.IsConnected) ServerManagesNotifications = true;
    }

    public void Dispose()
    {
        _signalk.OnConnectionChanged -= HandleConnectionChanged;
    }
}
