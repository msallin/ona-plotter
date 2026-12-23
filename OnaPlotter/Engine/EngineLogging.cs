using Microsoft.Extensions.Logging;

namespace OnaPlotter.Engine;

/// <summary>
/// The engine's way to log an error it caught and recovered from, so the
/// engine needs nothing of the app's Services to log. The rule is the app's
/// (<c>Services/HandledErrorLogging</c>, which forwards here): in Blazor
/// WebAssembly an entry at Error level goes to <c>console.error</c>, which the
/// error relay forwards to the Signal K server log, while Critical or
/// <c>Console.Error</c> would also raise Blazor's error bar over an app that
/// still works. So a handled error is logged at Error, never Critical.
/// </summary>
public static class EngineLogging
{
    /// <summary>Logs a handled error at Error level; the exception's type,
    /// message and stack follow the message.</summary>
    public static void LogHandledError(this ILogger logger, string message, Exception? exception = null)
        => logger.LogError(exception, "{HandledError}", message);
}
