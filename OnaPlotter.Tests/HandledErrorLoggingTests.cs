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
    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    [Test]
    public async Task LogHandledError_LogsAtErrorWithTheException()
    {
        var logger = new CapturingLogger();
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
        var logger = new CapturingLogger();

        logger.LogHandledError("Save route '{Leg 1}' failed");

        await Assert.That(logger.Entries[0].Message).IsEqualTo("Save route '{Leg 1}' failed");
        await Assert.That(logger.Entries[0].Exception).IsNull();
    }
}
