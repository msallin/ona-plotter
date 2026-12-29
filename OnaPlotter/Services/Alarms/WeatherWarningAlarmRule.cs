using OnaPlotter.Models;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Weather;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// WEATHER: one Warn banner per weather warning the server's Weather API
/// provider reports for the boat's position (signalk-openweather-provider
/// passes on the national services' alerts; open-meteo and GRIB report
/// none). Reads <see cref="WeatherForecastStore.Warnings"/>, which
/// <see cref="WeatherPoller"/> fetches while this rule is switched on.
/// <list type="bullet">
/// <item>Always <see cref="AlarmSeverity.Warn"/>: the wire carries free
/// text and no severity, and a guessed Danger klaxon at 3 am over a
/// "Small craft advisory" would teach the crew to ignore the banner.</item>
/// <item>Active from its start until its end. An end at or before the
/// start (signalk-openweather-provider builds both from the alert's start)
/// or no end counts as <see cref="UnknownEndWindow"/> after the start; a
/// warning with neither time is active while the provider lists it.</item>
/// <item>A warning stays up through a lost link (the provider's upstream
/// outage, the server offline) until its window ends: a gale warning must
/// not vanish because the boat sailed out of range. Once the list is older
/// than <see cref="StaleAfter"/> the banner says "as of" the last fetch.
/// A warning with neither time has no window, so it is dropped once the
/// list goes stale rather than kept up for ever.</item>
/// <item>Dismissing a warning keeps it down while the provider keeps
/// reporting it; a re-issue (new times or text, so a new key) alarms
/// again. Snoozing works per warning.</item>
/// <item>A warning another source already raised as
/// <c>notifications.environment.weather.*</c> (same type or details in
/// its message) is left to that notification.</item>
/// </list>
/// </summary>
public sealed class WeatherWarningAlarmRule : IAlarmRule
{
    internal static readonly TimeSpan UnknownEndWindow = TimeSpan.FromHours(24);
    internal static readonly TimeSpan StaleAfter = WeatherPoller.WarningsRefresh * 2;
    internal const int MaxMessageLength = 160;
    /// <summary>Longest type and source kept in the banner. With the
    /// longest end and "as of" times the parenthesis stays under 85
    /// characters, so type + times always fit in
    /// <see cref="MaxMessageLength"/>.</summary>
    internal const int MaxTypeLength = 60;
    internal const int MaxSourceLength = 40;
    internal const string NotificationPrefix = "notifications.environment.weather.";

    public AlarmRuleId Id => AlarmRuleId.Weather;
    private const string Title = "WEATHER";
    /// <summary>Below WIND SHIFT (300): an advisory about the hours
    /// ahead, not something happening to the boat now.</summary>
    public int Priority => 400;
    public bool AutoClear => true;

    private readonly WeatherForecastStore _store;
    private readonly ServerNotificationStore _notifications;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _dismissed = new(StringComparer.Ordinal);

    public WeatherWarningAlarmRule(WeatherForecastStore store, ServerNotificationStore notifications, TimeProvider time)
    {
        _store = store;
        _notifications = notifications;
        _time = time;
    }

    public AlarmInfo? Check(AlarmEvaluationContext ctx) => null;

    public IEnumerable<AlarmInfo> CheckMany(AlarmEvaluationContext ctx)
    {
        var warnings = _store.Warnings;
        ForgetDismissedNotIn(warnings);
        if (_store.WarningsFetchedUtc is not DateTime fetched) yield break;
        // The fetch time is fixed until the next fetch, so the text (and
        // with it the banner) stays the same tick to tick.
        string? asOf = ctx.Now - fetched > StaleAfter
            ? WeatherFormat.Clock(fetched, ctx.Now, _time.LocalTimeZone)
            : null;

        bool notificationsPresent = _notifications.AnyWithPrefix(NotificationPrefix);
        foreach (var w in warnings)
        {
            if (!IsActive(w, ctx.Now, out var end)) continue;
            if (asOf is not null && w.StartUtc is null && w.EndUtc is null) continue;
            if (IsDismissed(w.Key) || ctx.IsSnoozed(w.Key)) continue;
            if (notificationsPresent && RaisedByNotification(w)) continue;
            string? until = end is DateTime e ? WeatherFormat.Clock(e, ctx.Now, _time.LocalTimeZone) : null;
            yield return new AlarmInfo(
                RuleId: Id,
                Title: Title,
                Message: Message(w, until, asOf),
                Severity: AlarmSeverity.Warn,
                TargetKey: w.Key,
                TargetLabel: w.Type ?? "Weather warning",
                Snoozeable: true,
                TimeToEventMinutes: null);
        }
    }

    public void OnDismissed(AlarmInfo dismissed, DateTime at)
    {
        if (dismissed.TargetKey is not { } key) return;
        lock (_gate) _dismissed.Add(key);
    }

    /// <summary>
    /// Whether <paramref name="now"/> lies in the warning's active window,
    /// and the window's end (null when neither time is known). No start
    /// means "already started".
    /// <code>
    /// start 06:00, end 18:00, now 12:00 -> true, 18:00     now 18:00 -> false
    /// start 06:00, end 06:00, now 12:00 -> true, 06:00 + 24 h
    /// start 14:00, no end,    now 12:00 -> false (not yet)
    /// no start,    end 18:00, now 12:00 -> true, 18:00
    /// no start,    no end               -> true, null
    /// </code>
    /// </summary>
    internal static bool IsActive(WeatherWarning w, DateTime now, out DateTime? end)
    {
        if (w.StartUtc is not DateTime start)
        {
            end = w.EndUtc;
            return end is not DateTime e || now < e;
        }
        DateTime until = w.EndUtc is DateTime known && known > start ? known : start + UnknownEndWindow;
        end = until;
        return start <= now && now < until;
    }

    /// <summary>
    /// Banner text within <see cref="MaxMessageLength"/>: type and source
    /// are capped (<see cref="MaxTypeLength"/>, <see cref="MaxSourceLength"/>)
    /// and the details get the room left, so the end time and
    /// <paramref name="asOf"/> (a warning not refreshed since then) always
    /// show.
    /// <code>
    /// "Gale warning: Southwest 8 to severe gale 9 (until 18:00, MetService)"
    /// "Gale warning: Southwest 8 (until 18:00, MetService, as of 12:15)"
    /// "Small craft advisory (NWS)"     (no details, no end known)
    /// </code>
    /// </summary>
    internal static string Message(WeatherWarning w, string? until, string? asOf = null)
    {
        string head = Cut(w.Type ?? "Weather warning", MaxTypeLength);
        var parts = new List<string>(3);
        if (until is not null) parts.Add("until " + until);
        if (w.Source is { } source) parts.Add(Cut(source, MaxSourceLength));
        if (asOf is not null) parts.Add("as of " + asOf);
        string tail = parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "";
        int room = MaxMessageLength - head.Length - 2 - tail.Length;
        if (w.Details is not { } details || room < 2) return head + tail;
        return $"{head}: {Cut(details, room)}{tail}";
    }

    // "Southwest 8 to severe gale 9", 12 -> "Southwest 8…"
    private static string Cut(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "\u2026";

    private bool RaisedByNotification(WeatherWarning w)
    {
        string? detailsHead = w.Details is { } d ? d[..Math.Min(32, d.Length)] : null;
        foreach (var n in _notifications.ActiveView)
        {
            if (!n.Path.StartsWith(NotificationPrefix, StringComparison.Ordinal)) continue;
            if (n.HiddenByAcknowledge || n.Message is not { } message) continue;
            if (w.Type is { } type && message.Contains(type, StringComparison.OrdinalIgnoreCase)) return true;
            if (detailsHead is not null && message.Contains(detailsHead, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private bool IsDismissed(string key)
    {
        lock (_gate) return _dismissed.Contains(key);
    }

    private void ForgetDismissedNotIn(IReadOnlyList<WeatherWarning> warnings)
    {
        lock (_gate)
        {
            if (_dismissed.Count == 0) return;
            _dismissed.RemoveWhere(k => !warnings.Any(w => w.Key == k));
        }
    }
}
