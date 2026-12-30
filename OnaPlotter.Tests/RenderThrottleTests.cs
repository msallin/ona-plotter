using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class RenderThrottleTests
{
    /// <summary>A throttle on a fake clock, counting its fires.</summary>
    private sealed class Harness
    {
        public readonly FakeTimeProvider Time = TestClock.New();
        public int Fires;
        public Action? OnFire;
        public readonly RecordingLogger<RenderThrottle> Log = new();
        public RenderThrottle Throttle { get; }

        public Harness(int intervalMs = 300)
        {
            Throttle = new RenderThrottle(TimeSpan.FromMilliseconds(intervalMs), () =>
            {
                Fires++;
                OnFire?.Invoke();
            }, Time, Log);
        }

        public void Advance(int ms) => Time.Advance(TimeSpan.FromMilliseconds(ms));
    }

    /// <summary>Holds posted work until the test runs it.</summary>
    private sealed class QueuedContext : SynchronizationContext
    {
        public readonly Queue<(SendOrPostCallback Work, object? State)> Posted = new();

        public override void Post(SendOrPostCallback d, object? state) => Posted.Enqueue((d, state));
    }

    [Test]
    public async Task FirstRequest_FiresImmediately()
    {
        var h = new Harness();

        h.Throttle.Request();

        await Assert.That(h.Fires).IsEqualTo(1);
    }

    [Test]
    public async Task FirstRequest_FiresEvenWhenClockIsNearZero()
    {
        // A monotonic clock starts near zero on a freshly booted kiosk.
        int fires = 0;
        using var throttle = new RenderThrottle(TimeSpan.FromMilliseconds(300), () => fires++,
            new DelegateTimeProvider(static () => new DateTime(0, DateTimeKind.Utc)), NullLogger.Instance);

        throttle.Request();

        await Assert.That(fires).IsEqualTo(1);
    }

    [Test]
    public async Task BurstInsideInterval_CoalescesIntoOneTrailingFireAtItsEnd()
    {
        var h = new Harness();
        h.Throttle.Request();
        h.Advance(40);
        h.Throttle.Request();
        h.Advance(40);
        h.Throttle.Request();
        h.Throttle.Request();

        h.Advance(219);
        await Assert.That(h.Fires).IsEqualTo(1);

        h.Advance(1);
        await Assert.That(h.Fires).IsEqualTo(2);

        h.Advance(1_000);
        await Assert.That(h.Fires).IsEqualTo(2);
    }

    [Test]
    public async Task RequestAfterInterval_FiresImmediately()
    {
        var h = new Harness();
        h.Throttle.Request();
        h.Advance(300);

        h.Throttle.Request();

        await Assert.That(h.Fires).IsEqualTo(2);
    }

    [Test]
    public async Task TrailingFire_RestartsInterval()
    {
        var h = new Harness();
        h.Throttle.Request();
        h.Advance(100);
        h.Throttle.Request();
        h.Advance(200);                 // trailing fire at t=300

        h.Advance(50);
        h.Throttle.Request();          // 50 ms after the trailing fire

        h.Advance(249);
        await Assert.That(h.Fires).IsEqualTo(2);
        h.Advance(1);
        await Assert.That(h.Fires).IsEqualTo(3);
    }

    [Test]
    public async Task Dispose_DropsParkedTrailingFireAndLaterRequests()
    {
        var h = new Harness();
        h.Throttle.Request();
        h.Advance(10);
        h.Throttle.Request();

        h.Throttle.Dispose();
        h.Advance(1_000);
        h.Throttle.Request();

        await Assert.That(h.Fires).IsEqualTo(1);
    }

    [Test]
    public async Task TrailingFire_RunsOnTheRequestersContext()
    {
        var h = new Harness();
        h.Throttle.Request();
        var context = new QueuedContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try { h.Throttle.Request(); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }

        h.Advance(300);
        int beforePostRan = h.Fires;
        var (work, state) = context.Posted.Dequeue();
        work(state);

        await Assert.That(beforePostRan).IsEqualTo(1);
        await Assert.That(h.Fires).IsEqualTo(2);
    }

    [Test]
    public async Task TrailingFireThatThrows_IsLogged_AndLaterFiresStillCome()
    {
        var h = new Harness();
        h.Throttle.Request();
        h.OnFire = () => throw new InvalidOperationException("render failed");
        h.Throttle.Request();

        h.Advance(300);                 // must not throw out of the timer
        h.OnFire = null;
        h.Throttle.Request();
        h.Advance(300);

        await Assert.That(h.Fires).IsEqualTo(3);
        var (level, message, exception) = h.Log.Entries.Single();
        await Assert.That(level).IsEqualTo(LogLevel.Error);
        await Assert.That(message).IsEqualTo("[render] a delayed render failed");
        await Assert.That(exception?.Message).IsEqualTo("render failed");
    }

    [Test]
    public async Task SelfDeltaStorm_CapsFireRate()
    {
        // 30 deltas/s for 3 s against a 300 ms throttle: about 3-4 renders
        // per second instead of 30.
        var h = new Harness();
        for (int i = 0; i < 90; i++)
        {
            h.Throttle.Request();
            h.Advance(33);
        }

        await Assert.That(h.Fires).IsLessThanOrEqualTo(12);
        await Assert.That(h.Fires).IsGreaterThanOrEqualTo(9);
    }

    [Test]
    public async Task NonPositiveInterval_Throws()
    {
        await Assert.That(() => new RenderThrottle(TimeSpan.Zero, () => { }, TimeProvider.System, NullLogger.Instance))
            .ThrowsExactly<ArgumentOutOfRangeException>();
        await Assert.That(() => new RenderThrottle(TimeSpan.FromMilliseconds(-1), () => { }, TimeProvider.System, NullLogger.Instance))
            .ThrowsExactly<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task SystemClock_DeliversTrailingFire()
    {
        int fires = 0;
        var done = new TaskCompletionSource();
        using var t = new RenderThrottle(TimeSpan.FromMilliseconds(20), () =>
        {
            if (Interlocked.Increment(ref fires) == 2) done.TrySetResult();
        }, TimeProvider.System, NullLogger.Instance);
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            t.Request();
            t.Request();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }

        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(fires).IsEqualTo(2);
    }
}
