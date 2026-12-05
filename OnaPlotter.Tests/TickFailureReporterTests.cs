using Microsoft.Extensions.Logging;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins how a failing per-tick chart update reaches the helm and the
/// server log: once per failure streak, again after a recovery.
/// </summary>
public class TickFailureReporterTests
{
    private static (TickFailureReporter Reporter, RecordingLogger<TickFailureReporter> Logger, FakeToastService Toasts) Create()
    {
        var logger = new RecordingLogger<TickFailureReporter>();
        var toasts = new FakeToastService();
        return (new TickFailureReporter(logger, toasts), logger, toasts);
    }

    [Test]
    public async Task FailingEveryTick_LogsAndToastsOnce()
    {
        // A JS regression makes every 1 Hz tick throw: the chart stops
        // following the boat. The helm gets one toast, the server log
        // one handled error, not one per second.
        var (reporter, logger, toasts) = Create();

        for (int i = 0; i < 10; i++)
            reporter.Failed("interop", "[interop] HandleDataChanged failed", new InvalidOperationException("x"));

        await Assert.That(logger.Entries.Count).IsEqualTo(1);
        await Assert.That(logger.Entries[0].Level).IsEqualTo(LogLevel.Error);
        await Assert.That(toasts.Shown).IsEquivalentTo(new[] { (ToastLevel.Error, TickFailureReporter.ToastMessage) });
    }

    [Test]
    public async Task FailureAfterRecovery_IsReportedAgain()
    {
        var (reporter, logger, toasts) = Create();
        reporter.Failed("interop", "a", new InvalidOperationException());
        reporter.Succeeded();
        reporter.Failed("interop", "b", new InvalidOperationException());

        await Assert.That(logger.Entries.Count).IsEqualTo(2);
        await Assert.That(toasts.Shown.Count).IsEqualTo(2);
    }

    [Test]
    public async Task DifferentFaultsInOneStreak_AreEachLogged()
    {
        var (reporter, logger, _) = Create();
        reporter.Failed("interop", "a", new InvalidOperationException());
        reporter.Failed("System.NullReferenceException", "b", new NullReferenceException());
        reporter.Failed("interop", "a", new InvalidOperationException());

        await Assert.That(logger.Entries.Select(e => e.Message)).IsEquivalentTo(new[] { "a", "b" });
    }

    [Test]
    public async Task Succeeded_WithoutFailures_IsQuiet()
    {
        var (reporter, logger, toasts) = Create();
        reporter.Succeeded();
        await Assert.That(logger.Entries).IsEmpty();
        await Assert.That(toasts.Shown).IsEmpty();
    }
}
