using TUnit.Core;

namespace OnaPlotter.Tests;

/// <summary>
/// Runs a test the way the Blazor WebAssembly runtime runs app code: one
/// logical thread. Every continuation the test sets off (an await on a
/// task several callers wait for, a timer, Task.Yield) is queued to one
/// exclusive scheduler and runs after the current step, never beside it.
/// <para>Without it TUnit runs tests on the thread pool with no
/// synchronization context. When several awaits wait on the same task,
/// .NET runs the extra continuations on the thread pool, which in a test
/// process runs them in parallel with the test itself, so code built for
/// the single-threaded browser (the chart controller's dictionaries) is
/// mutated from two threads at once. In the browser the same queued work
/// runs later on the one thread.</para>
/// <para>Use it for any test that drives the chart controller (or other
/// single-threaded app code) through interleavings.</para>
/// </summary>
public sealed class SingleThreadedExecutor : GenericAbstractExecutor
{
    /// <summary>For fakes the code under test calls: throws unless it runs
    /// on this executor's one thread (the thread pool's default scheduler
    /// means a continuation escaped to run beside the test).</summary>
    public static void RequireOneThread()
    {
        if (TaskScheduler.Current == TaskScheduler.Default)
            throw new InvalidOperationException("Code under test ran off the test's one thread (SingleThreadedExecutor)");
    }

    protected override ValueTask ExecuteAsync(Func<ValueTask> action)
    {
        var scheduler = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
        var test = Task.Factory.StartNew(
            () => action().AsTask(), CancellationToken.None, TaskCreationOptions.DenyChildAttach, scheduler);
        return new ValueTask(test.Unwrap());
    }
}
