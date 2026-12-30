using OnaPlotter.Services.Startup;

namespace OnaPlotter.Tests.Startup;

public class BackgroundLoopTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly TimerAwareFakeTimeProvider _clock = new(new DateTimeOffset(TestClock.FixedUtcNow));
    private readonly RecordingLogger<BackgroundLoopTests> _log = new();

    private Task Run(Func<CancellationToken, Task<bool>> pass, CancellationToken ct) =>
        BackgroundLoop.RunAsync(pass, () => Wait, _clock, _log, "x", ct);

    [Test]
    [Arguments(false)]
    [Arguments(true)] // of a request that timed out, not of the loop
    public async Task APassThatThrows_IsLogged_AndTheNextComesAfterTheWait_UntilOneIsDone(bool isCancel)
    {
        int passes = 0;

        var loop = Run(_ => ++passes switch
        {
            1 => throw (isCancel ? new OperationCanceledException() : new InvalidOperationException()),
            2 => Task.FromResult(false),
            _ => Task.FromResult(true),
        }, CancellationToken.None);
        await Assert.That((passes, _log.Entries.Count)).IsEqualTo((1, 1));
        await _clock.AdvanceWhenArmedAsync(1, Wait);
        await _clock.AdvanceWhenArmedAsync(2, Wait);

        await loop.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That((passes, _log.Entries.Count)).IsEqualTo((3, 1));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ACancel_EndsIt_AndIsNoFault(bool duringAPass)
    {
        using var cts = new CancellationTokenSource();
        int passes = 0;

        var loop = Run(async ct =>
        {
            passes++;
            if (duringAPass) await Task.Delay(Timeout.Infinite, ct);
            return false;
        }, cts.Token);
        await cts.CancelAsync();

        await loop.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That((passes, _log.Entries.Count)).IsEqualTo((1, 0));
    }
}
