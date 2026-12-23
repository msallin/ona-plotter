using Microsoft.Extensions.Time.Testing;

namespace OnaPlotter.Tests;

/// <summary>
/// <see cref="FakeTimeProvider"/> that lets a test wait until the code
/// under test has armed a timer before it advances the clock.
/// <para>
/// <see cref="FakeTimeProvider.Advance"/> only fires timers that already
/// exist. A background loop that records its API call and only then
/// reaches <c>Task.Delay(backoff, time, ct)</c> can lose that race: the
/// test sees the call, advances, and the timer created a moment later
/// sits at the new "now + backoff" forever. Waiting on
/// <see cref="WaitForTimersCreatedAsync"/> instead of on the API call
/// closes the window: once the N-th timer exists, an advance is
/// guaranteed to reach it.
/// </para>
/// <para>
/// The count is cumulative (every <see cref="CreateTimer"/> call, fired
/// or disposed), so a test computes the target from how many waits the
/// code under test has started so far.
/// </para>
/// </summary>
internal class TimerAwareFakeTimeProvider(DateTimeOffset startDateTime)
    : FakeTimeProvider(startDateTime)
{
    /// <summary>Safety net for a wait that never completes. Generous
    /// because it only matters when the code under test is broken; a
    /// passing run never waits on it.</summary>
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly List<(int Target, TaskCompletionSource Signal)> _waiters = [];
    private readonly List<(TimeSpan DueTime, int Target, TaskCompletionSource Signal)> _dueWaiters = [];
    private readonly Dictionary<TimeSpan, int> _createdByDue = [];
    private int _created;

    /// <summary>Number of timers created so far.</summary>
    public int TimersCreated
    {
        get { lock (_gate) return _created; }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        // Register with the base clock first so the timer is armed by
        // the time any waiter wakes up and advances.
        var timer = base.CreateTimer(callback, state, dueTime, period);
        List<TaskCompletionSource> ready = [];
        lock (_gate)
        {
            _created++;
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Target <= _created)
                {
                    ready.Add(_waiters[i].Signal);
                    _waiters.RemoveAt(i);
                }
            }
            int byDue = _createdByDue[dueTime] = _createdByDue.GetValueOrDefault(dueTime) + 1;
            for (int i = _dueWaiters.Count - 1; i >= 0; i--)
            {
                if (_dueWaiters[i].DueTime == dueTime && _dueWaiters[i].Target <= byDue)
                {
                    ready.Add(_dueWaiters[i].Signal);
                    _dueWaiters.RemoveAt(i);
                }
            }
        }
        foreach (var signal in ready) signal.TrySetResult();
        return timer;
    }

    /// <summary>Completes once at least <paramref name="count"/> timers
    /// have been created. Throws <see cref="TimeoutException"/> after a
    /// real-time safety timeout so a broken loop fails the test instead
    /// of hanging the run.</summary>
    public Task WaitForTimersCreatedAsync(int count, TimeSpan? timeout = null)
    {
        TaskCompletionSource signal;
        lock (_gate)
        {
            if (_created >= count) return Task.CompletedTask;
            // Asynchronous continuations: the signal is set from inside
            // CreateTimer on the loop's thread, which must not run the
            // test's next step (an Advance) inline before it returns.
            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((count, signal));
        }
        return signal.Task.WaitAsync(timeout ?? DefaultTimeout);
    }

    /// <summary>Completes once the <paramref name="occurrence"/>-th timer
    /// armed with exactly <paramref name="dueTime"/> exists: a way to wait
    /// for one particular wait of the code under test (its hold, its
    /// backoff) whatever other timers it arms around it.</summary>
    public Task WaitForTimerAsync(TimeSpan dueTime, int occurrence, TimeSpan? timeout = null)
    {
        TaskCompletionSource signal;
        lock (_gate)
        {
            if (_createdByDue.GetValueOrDefault(dueTime) >= occurrence) return Task.CompletedTask;
            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _dueWaiters.Add((dueTime, occurrence, signal));
        }
        return signal.Task.WaitAsync(timeout ?? DefaultTimeout);
    }

    /// <summary>Waits for the <paramref name="timerNumber"/>-th timer to
    /// exist, then advances the clock by <paramref name="delta"/>.</summary>
    public async Task AdvanceWhenArmedAsync(int timerNumber, TimeSpan delta)
    {
        await WaitForTimersCreatedAsync(timerNumber);
        Advance(delta);
    }
}
