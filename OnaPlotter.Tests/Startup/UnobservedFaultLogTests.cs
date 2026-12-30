using Microsoft.Extensions.Logging;
using OnaPlotter.Services.Startup;

namespace OnaPlotter.Tests.Startup;

public class UnobservedFaultLogTests
{
    // Called as the runtime does, which waits for a garbage collection first.
    [Test]
    public async Task WhatATaskThrewThatNobodyAwaited_IsLoggedAsAHandledError()
    {
        var logger = new RecordingLogger<UnobservedFaultLog>();
        var fault = new UnobservedTaskExceptionEventArgs(new AggregateException(new InvalidOperationException("broken")));

        new UnobservedFaultLog(logger).Log(null, fault);

        await Assert.That(logger.Entries).IsEquivalentTo(
            [(LogLevel.Error, "[app] a task nobody awaited failed", (Exception?)fault.Exception)]);
        await Assert.That(fault.Observed).IsTrue();
    }

    public static IEnumerable<Func<(Exception[] Thrown, bool IsLogged)>> Cancellations()
    {
        yield return () => ([new TaskCanceledException()], false);
        // What the browser throws in a request when the page is reloaded.
        yield return () => ([new Exception("AbortError")], false);
        yield return () => ([new Exception("AbortError: signal is aborted without reason")], false);
        yield return () => ([new Exception("TypeError: x is undefined")], true);
        yield return () => ([new Exception("AbortError"), new InvalidOperationException("broken")], true);
    }

    [Test]
    [MethodDataSource(nameof(Cancellations))]
    public async Task ACancelledTask_IsNoFault(Exception[] thrown, bool isLogged)
    {
        var logger = new RecordingLogger<UnobservedFaultLog>();
        var fault = new UnobservedTaskExceptionEventArgs(new AggregateException(thrown));

        new UnobservedFaultLog(logger).Log(null, fault);

        await Assert.That(logger.Entries.Count).IsEqualTo(isLogged ? 1 : 0);
        await Assert.That(fault.Observed).IsTrue();
    }
}
