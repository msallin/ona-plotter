using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services.Startup;

namespace OnaPlotter.Tests.Startup;

/// <summary>The app's clock, over a fake one in the system's place: a timer's
/// callback that throws is logged once and ends nothing.</summary>
public class GuardedTimeProviderTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly FakeTimeProvider _system = new(TestClock.FixedUtcNow);
    private readonly RecordingLogger<GuardedTimeProvider> _logger = new();
    private readonly GuardedTimeProvider _time;

    public GuardedTimeProviderTests() => _time = new(_system, _logger);

    [Test]
    public async Task ACallbackThatThrows_IsLoggedOncePerStreak_AndTheTimerGoesOn()
    {
        var fault = new InvalidOperationException("broken");
        bool fails = true;
        int ticks = 0;
        using var timer = _time.CreateTimer(_ =>
        {
            ticks++;
            if (fails) throw fault;
        }, null, Second, Second);

        for (int i = 0; i < 3; i++) _system.Advance(Second);

        await Assert.That(ticks).IsEqualTo(3);
        await Assert.That(_logger.Entries).IsEquivalentTo(
            [(LogLevel.Error, "[timer] a callback failed", (Exception?)fault)]);

        fails = false;
        _system.Advance(Second);
        fails = true;
        _system.Advance(Second);

        await Assert.That(ticks).IsEqualTo(5);
        await Assert.That(_logger.Entries.Count).IsEqualTo(2);
    }

    [Test]
    public async Task TwoTimersThatFail_AreEachLogged()
    {
        using var one = _time.CreateTimer(_ => throw new InvalidOperationException(), null, Second, Second);
        using var other = _time.CreateTimer(_ => throw new InvalidOperationException(), null, Second, Second);

        _system.Advance(2 * Second);

        await Assert.That(_logger.Entries.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ATimer_GetsItsState_AndCanBeSetAnewAndStopped()
    {
        List<object?> got = [];
        var timer = _time.CreateTimer(got.Add, "state", Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _system.Advance(Second);
        await Assert.That(got).IsEmpty();

        timer.Change(Second, Second);
        _system.Advance(Second);
        await Assert.That(got).IsEquivalentTo(new object?[] { "state" });

        timer.Dispose();
        _system.Advance(Second);
        await Assert.That(got.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ADelay_CompletesInItsTime_AndCancels()
    {
        using var cancel = new CancellationTokenSource();
        var delay = Task.Delay(Second, _time);
        var cancelled = Task.Delay(Second, _time, cancel.Token);

        cancel.Cancel();
        await Assert.That(async () => await cancelled).Throws<TaskCanceledException>();
        await Assert.That(delay.IsCompleted).IsFalse();

        _system.Advance(Second);
        await delay;
    }

    [Test]
    public async Task TheTime_IsTheSystems()
    {
        _system.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("boat", TimeSpan.FromHours(3), null, null));
        _system.Advance(Second);

        await Assert.That(_time.GetUtcNow()).IsEqualTo(_system.GetUtcNow());
        await Assert.That(_time.GetLocalNow().Offset).IsEqualTo(TimeSpan.FromHours(3));
        await Assert.That(_time.GetTimestamp()).IsEqualTo(_system.GetTimestamp());
        await Assert.That(_time.TimestampFrequency).IsEqualTo(_system.TimestampFrequency);
    }
}
