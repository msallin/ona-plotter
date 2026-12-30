using Microsoft.Extensions.Hosting;

namespace OnaPlotter.Services.Startup;

/// <summary>
/// Logs what a task threw that nobody awaited. The runtime tells of it when it
/// collects the task, so it comes late: enough to find out why something
/// silently did nothing, not to tell the helm.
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
        logger.LogHandledError("[app] a task nobody awaited failed", fault.Exception);
    }
}
