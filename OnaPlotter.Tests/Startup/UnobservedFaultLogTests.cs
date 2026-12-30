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
}
