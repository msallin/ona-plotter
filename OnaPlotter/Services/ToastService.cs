using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;

namespace OnaPlotter.Services;

/// <summary>
/// In-memory toast notification queue. Renders a stack of transient
/// messages that auto-dismiss after a configurable duration; pinned
/// messages stay until explicitly dismissed.
/// </summary>
public sealed class ToastService : IToastService
{
    private readonly List<Toast> _toasts = [];
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    public ToastService(TimeProvider time, ILogger<ToastService> logger)
    {
        _time = time;
        _logger = logger;
    }

    /// <summary>For tests that only look at the toasts: discards
    /// <see cref="LogException"/>'s log entry. DI resolves
    /// <see cref="ToastService(TimeProvider, ILogger{ToastService})"/>.</summary>
    public ToastService(TimeProvider time) : this(time, NullLogger<ToastService>.Instance) { }

    /// <summary>System clock, no logging; see <see cref="ToastService(TimeProvider)"/>.</summary>
    public ToastService() : this(TimeProvider.System) { }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    public IReadOnlyList<Toast> Active
    {
        get
        {
            // Pinned toasts are kept regardless of ExpiresAt so a
            // long-running MOB read-back doesn't disappear under the
            // helm's finger. Everything else expires on the dot.
            _toasts.RemoveAll(t => !t.IsPinned && t.ExpiresAt <= UtcNow());
            return _toasts;
        }
    }

    public event Action? OnChanged;

    public void Show(string message, ToastLevel level = ToastLevel.Info, int durationSec = 4)
    {
        // Dedup: a flaky transport firing the same "Failed to fetch"
        // many times in quick succession would otherwise stack five
        // identical cards on top of each other. If the same
        // (message, level) is already active, refresh its expiry so
        // the latest occurrence drives the dismissal clock and skip
        // the new entry. Pinned toasts are not deduplicated - a
        // pinned card has no expiry to refresh, and the only call site
        // (MOB) won't fire identical lat/lon often enough to matter.
        for (int i = 0; i < _toasts.Count; i++)
        {
            var existing = _toasts[i];
            if (!existing.IsPinned
                && existing.Level == level
                && existing.Message == message
                && existing.ActionLabel is null)
            {
                _toasts[i] = existing with { ExpiresAt = UtcNow().AddSeconds(durationSec) };
                OnChanged?.Invoke();
                return;
            }
        }

        var t = new Toast(Guid.NewGuid(), message, level, UtcNow().AddSeconds(durationSec));
        _toasts.Add(t);
        OnChanged?.Invoke();

        ScheduleAutoDismiss(t.Id, TimeSpan.FromSeconds(durationSec));
    }

    public void Success(string message) => Show(message, ToastLevel.Success);
    public void Warning(string message) => Show(message, ToastLevel.Warning);
    public void Error(string message) => Show(message, ToastLevel.Error, durationSec: 6);
    /// <summary>Info-level toast convenience helper, shorthand for
    /// <c>Toasts.Show(msg, ToastLevel.Info)</c> and symmetric with
    /// Success / Warning / Error. Default duration matches Show's
    /// default.</summary>
    public void Info(string message) => Show(message, ToastLevel.Info);

    /// <summary>Adds a toast with an action button (e.g. "Undo" after a
    /// destructive operation). The action runs asynchronously; any
    /// exception is swallowed so a flaky restore doesn't crash the UI.</summary>
    public Guid ShowAction(string message, string actionLabel, Func<Task> action,
        ToastLevel level = ToastLevel.Info, int durationSec = 6)
    {
        var t = new Toast(Guid.NewGuid(), message, level,
            UtcNow().AddSeconds(durationSec), actionLabel, action);
        _toasts.Add(t);
        OnChanged?.Invoke();
        ScheduleAutoDismiss(t.Id, TimeSpan.FromSeconds(durationSec));
        return t.Id;
    }

    /// <inheritdoc/>
    public Guid Pinned(string message, ToastLevel level = ToastLevel.Info)
    {
        // ExpiresAt is irrelevant on a pinned toast - the Active
        // sweep skips them - but DateTime.MaxValue makes the intent
        // visible if the value ever surfaces in a debugger.
        var t = new Toast(Guid.NewGuid(), message, level, DateTime.MaxValue, IsPinned: true);
        _toasts.Add(t);
        OnChanged?.Invoke();
        return t.Id;
    }

    /// <inheritdoc/>
    public Guid PinnedAction(string message, string actionLabel, Func<Task> action,
        ToastLevel level = ToastLevel.Info)
    {
        var t = new Toast(Guid.NewGuid(), message, level, DateTime.MaxValue,
            actionLabel, action, IsPinned: true);
        _toasts.Add(t);
        OnChanged?.Invoke();
        return t.Id;
    }

    /// <inheritdoc/>
    public void LogException(Exception ex, string action)
    {
        // Logged as a handled error (HandledErrorLogging): the browser
        // console gets it at error level and errorRelayBoot.js forwards
        // it to the SignalK server log, without Blazor's error bar. The
        // toast stays helm-facing only.
        //
        // Sanitise the action subject: newlines and control chars in
        // user-supplied verb phrases (e.g. a waypoint name interpolated
        // into a "Save waypoint 'X' failed" call) would otherwise split
        // the SK server's log entry into two records, confusing log
        // aggregation. Strip them at the boundary; the toast itself
        // is auto-encoded by Blazor at render time.
        var safeAction = SanitiseLogText(action);
        _logger.LogHandledError($"OnaPlotter: {safeAction} failed", ex);
        Show($"{action} failed", ToastLevel.Error, durationSec: 6);
    }

    /// <summary>Strip newlines and ASCII control characters (excluding
    /// tab) from a string before it's written to a single-line log
    /// channel. Pure helper, no allocation when the input is already
    /// clean.</summary>
    private static string SanitiseLogText(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        bool needsScrub = false;
        foreach (var c in input)
        {
            if (c == '\n' || c == '\r' || (c < 0x20 && c != '\t'))
            {
                needsScrub = true;
                break;
            }
        }
        if (!needsScrub) return input;
        var sb = new System.Text.StringBuilder(input.Length);
        foreach (var c in input)
        {
            if (c == '\n' || c == '\r') sb.Append(' ');
            else if (c < 0x20 && c != '\t') sb.Append(' ');
            else sb.Append(c);
        }
        return sb.ToString();
    }

    public void Dismiss(Guid id)
    {
        _toasts.RemoveAll(x => x.Id == id);
        OnChanged?.Invoke();
    }

    /// <summary>Fire-and-forget delayed removal. Pulled into a helper
    /// so Show / ShowAction share one body. Pinned toasts skip this
    /// path entirely (no auto-dismiss).
    /// <para>
    /// Show()'s dedup branch moves a toast's ExpiresAt without touching
    /// this timer. A timer that finds the toast not yet expired therefore
    /// waits for what is left: removing it would cut the latest occurrence
    /// short, and giving up would leave it on screen until something else
    /// redraws. An earlier expiry shows only when the timer runs out.
    /// </para></summary>
    private void ScheduleAutoDismiss(Guid id, TimeSpan delay)
    {
        // Scheduled on the injected clock (like the ExpiresAt stamps) so
        // a fake clock drives the dismissal as well as the expiry. The
        // continuation runs on the thread that completes the delay: the
        // toast list is a plain List, and a thread-pool hop would let the
        // removal race a reader of Active (a FakeTimeProvider.Advance
        // completes the delay on the test's thread, so the dismissal is
        // done before Advance returns). It matches the awaited
        // Task.Delay(..., TimeProvider) sites, whose continuations already
        // run inline on the completing thread; don't drop the options.
        _ = Task.Delay(delay, _time).ContinueWith(_ =>
        {
            // Swallow ObjectDisposedException explicitly: app shutdown
            // can fire OnChanged against an already-disposed
            // MainLayout subscriber. Other exception types continue
            // to propagate to TaskScheduler.UnobservedTaskException.
            try
            {
                if (_toasts.Find(x => x.Id == id) is { } toast
                    && toast.ExpiresAt - UtcNow() is var left && left > TimeSpan.Zero)
                {
                    // Whole milliseconds, rounded up: Task.Delay cuts a
                    // fraction off, and a delay of 0 completes at once.
                    ScheduleAutoDismiss(id, TimeSpan.FromMilliseconds(Math.Ceiling(left.TotalMilliseconds)));
                    return;
                }
                // Announced also when Active has swept the toast already:
                // the card may still be on screen.
                Dismiss(id);
            }
            catch (ObjectDisposedException) { /* tear-down race */ }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
