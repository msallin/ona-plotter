using System.Globalization;
using Microsoft.Extensions.Logging;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// Logs the failures of one renderer's entry points without flooding: the
/// handled-error log goes to the error relay, and a frame that throws
/// throws again 60 times a second. The first <see cref="LoggedInFull"/>
/// failures are logged in full; after that one line per
/// <see cref="SummaryEvery"/> carries the count and the last exception
/// (a <see cref="LogGate.EveryNth"/> gate). Each renderer bridge owns one,
/// so a later map's failures are logged in full too.
/// </summary>
public sealed class FailureLog(ILogger logger)
{
    public const int LoggedInFull = 3;
    public const int SummaryEvery = 100;

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private LogGate _gate = LogGate.EveryNth(LoggedInFull, SummaryEvery);

    public long Count => _gate.Count;

    public void Log(string entry, Exception exception)
    {
        if (!_gate.ShouldLog()) return;
        long n = _gate.Count;
        if (n <= LoggedInFull)
            _logger.LogHandledError(string.Create(CultureInfo.InvariantCulture, $"[gl] {entry} failed"), exception);
        else
            _logger.LogHandledError(string.Create(CultureInfo.InvariantCulture, $"[gl] {n} renderer entry points have failed; the last, {entry}"), exception);
    }
}
