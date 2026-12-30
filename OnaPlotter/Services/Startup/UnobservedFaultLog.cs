using Microsoft.Extensions.Hosting;

namespace OnaPlotter.Services.Startup;

/// <summary>
/// Logs what a task threw that nobody awaited. The runtime tells of it when it
/// collects the task, so it comes late: enough to find out why something
/// silently did nothing, not to tell the helm. A cancelled task is no fault.
/// </summary>
public sealed class UnobservedFaultLog(ILogger<UnobservedFaultLog> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        TaskScheduler.UnobservedTaskException += Log;
        return Task.CompletedTask;
    }

    // The event is the process's, and would keep this alive.
    public Task StopAsync(CancellationToken cancellationToken)
    {
        TaskScheduler.UnobservedTaskException -= Log;
        return Task.CompletedTask;
    }

    internal void Log(object? sender, UnobservedTaskExceptionEventArgs fault)
    {
        fault.SetObserved();
        if (fault.Exception.Flatten().InnerExceptions.All(IsCancellation)) return;
        logger.LogHandledError("[app] a task nobody awaited failed", fault.Exception);
    }

    // The browser ends the requests of a page that is left or reloaded with
    // an AbortError of its own: a JSException, which only a browser can make.
    private static bool IsCancellation(Exception thrown) =>
        thrown is OperationCanceledException
        || thrown.Message.StartsWith("AbortError", StringComparison.Ordinal);
}
