using Microsoft.Extensions.Logging;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the handled-error log level: Error reaches console.error (and
/// the SignalK server relay) without Blazor's error bar; Critical
/// would raise the bar.
/// </summary>
public class HandledErrorLoggingTests
{
    [Test]
    public async Task LogHandledError_LogsAtErrorWithTheException()
    {
        var logger = new RecordingLogger<HandledErrorLoggingTests>();
        var ex = new InvalidOperationException("boom");

        logger.LogHandledError("[history] init failed", ex);

        await Assert.That(logger.Entries.Count).IsEqualTo(1);
        await Assert.That(logger.Entries[0].Level).IsEqualTo(LogLevel.Error);
        await Assert.That(logger.Entries[0].Message).IsEqualTo("[history] init failed");
        await Assert.That(logger.Entries[0].Exception).IsSameReferenceAs(ex);
    }

    [Test]
    public async Task LogHandledError_MessageIsNotATemplate()
    {
        // A message that carries braces (a route name, a JSON snippet)
        // is logged verbatim, not parsed as a structured template.
        var logger = new RecordingLogger<HandledErrorLoggingTests>();

        logger.LogHandledError("Save route '{Leg 1}' failed");

        await Assert.That(logger.Entries[0].Message).IsEqualTo("Save route '{Leg 1}' failed");
        await Assert.That(logger.Entries[0].Exception).IsNull();
    }
}
