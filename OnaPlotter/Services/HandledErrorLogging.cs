using Microsoft.Extensions.Logging;

namespace OnaPlotter.Services;

/// <summary>
/// The one way to log an error the app has caught and recovered from.
///
/// In Blazor WebAssembly every write to stderr (<c>Console.Error</c>, an
/// <c>ILogger</c> at Critical level) goes to the runtime's error hook,
/// which logs it with <c>console.error</c> AND shows Blazor's
/// "An unhandled error has occurred" bar over an app that is still
/// working. An <c>ILogger</c> entry at Error level calls
/// <c>console.error</c> directly: no error bar, and errorRelayBoot.js's
/// <c>console.error</c> wrapper still forwards it to the SignalK server
/// log. So a handled error is logged at Error, never Critical and never
/// through <c>Console.Error</c> (a source test bans the latter).
/// </summary>
public static class HandledErrorLogging
{
    /// <summary>Logs a handled error at Error level; see the class
    /// summary. The exception's type, message and stack follow the
    /// message in the browser console and the relayed entry.</summary>
    public static void LogHandledError(this ILogger logger, string message, Exception? exception = null)
        => Engine.EngineLogging.LogHandledError(logger, message, exception);
}
