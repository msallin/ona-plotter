using Microsoft.Extensions.Logging;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Reports failures of the chart's per-tick update (about once a second)
/// once per failure streak: the first failure of each kind is logged as a
/// handled error (browser console + SignalK server log) and tells the
/// helm with one "Chart update failed" toast, because the chart stops
/// following the boat while the tick keeps failing. Repeats stay quiet
/// until a tick completes; a failure after that is reported again.
/// Not thread-safe: use it from the renderer's dispatcher.
/// </summary>
public sealed class TickFailureReporter
{
    /// <summary>Toast text; stable so the toast service dedupes it.</summary>
    public const string ToastMessage = "Chart update failed";

    private readonly ILogger _logger;
    private readonly IToastService _toasts;
    // One gate per failure kind, until the next completed tick.
    private readonly Dictionary<string, LogGate> _reported = [];

    public TickFailureReporter(ILogger logger, IToastService toasts)
    {
        _logger = logger;
        _toasts = toasts;
    }

    /// <summary>A tick failed with <paramref name="ex"/>; <paramref name="kind"/>
    /// names the failure (e.g. "interop" or the exception type) so two
    /// different faults in one streak are each logged.</summary>
    public void Failed(string kind, string message, Exception ex)
    {
        if (!_reported.ShouldLog(kind)) return;
        _logger.LogHandledError(message, ex);
        _toasts.Error(ToastMessage);
    }

    /// <summary>A tick completed: the streak is over.</summary>
    public void Succeeded()
    {
        if (_reported.Count > 0) _reported.Clear();
    }
}
