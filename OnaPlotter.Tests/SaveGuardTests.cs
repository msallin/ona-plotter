using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

public class SaveGuardTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly TaskCompletionSource _firstEnded = new();
    private int _givenUp, _ended, _slow;

    private SaveGuard NewGuard()
    {
        SaveGuard guard = null!;
        return guard = new(_time, NullLogger.Instance, () => _givenUp++, () =>
        {
            if (guard.InFlight)
            {
                _slow++;
                return;
            }
            _ended++;
            _firstEnded.TrySetResult();
        });
    }

    [Test]
    public async Task ASecondTap_DoesNotSaveAgain_UntilTheFirstIsThrough()
    {
        var guard = NewGuard();
        var answer = new TaskCompletionSource();
        int saves = 0;
        Task Save(CancellationToken ct) { saves++; return answer.Task; }

        var first = guard.RunAsync(Save);
        await guard.RunAsync(Save);
        await Assert.That((saves, guard.InFlight, _ended)).IsEqualTo((1, true, 0));

        answer.SetResult();
        await first;
        await Assert.That((guard.InFlight, _ended, _givenUp)).IsEqualTo((false, 1, 0));
        await guard.RunAsync(Save);
        await Assert.That(saves).IsEqualTo(2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ASaveThatHangs_IsCancelledAndGivenUp_AndTheNextOneRuns(bool failsLater)
    {
        var guard = NewGuard();
        var hangs = new TaskCompletionSource();
        CancellationToken token = default;
        var first = guard.RunAsync(ct => { token = ct; return hangs.Task; });

        _time.Advance(SaveGuard.Limit - TimeSpan.FromSeconds(1));
        await Assert.That((guard.InFlight, token.IsCancellationRequested)).IsEqualTo((true, false));
        _time.Advance(TimeSpan.FromSeconds(1));
        await _firstEnded.Task;
        await Assert.That((_givenUp, token.IsCancellationRequested)).IsEqualTo((1, true));
        // Its token lives until the save is through.
        await Assert.That(first.IsCompleted).IsFalse();

        // The first one ends while a second is under way, and does not touch it.
        var answer = new TaskCompletionSource();
        var second = guard.RunAsync(_ => answer.Task);
        if (failsLater) hangs.SetException(new InvalidOperationException("late")); else hangs.SetResult();
        await first;
        await Assert.That((guard.InFlight, _ended, _givenUp)).IsEqualTo((true, 1, 1));
        answer.SetResult();
        await second;
        await Assert.That(guard.InFlight).IsFalse();
    }

    [Test]
    public async Task ASlowSave_CanBeGivenUpByTheHelm_AndTheNextOneStartsAfresh()
    {
        var guard = NewGuard();
        guard.GiveUp();
        var hangs = new TaskCompletionSource();
        CancellationToken token = default;
        var first = guard.RunAsync(ct => { token = ct; return hangs.Task; });
        _time.Advance(SaveGuard.SlowAfter - TimeSpan.FromSeconds(1));
        await Assert.That((guard.IsSlow, _slow)).IsEqualTo((false, 0));
        _time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That((guard.IsSlow, _slow, token.IsCancellationRequested)).IsEqualTo((true, 1, false));

        guard.GiveUp();
        await _firstEnded.Task;

        await Assert.That((guard.InFlight, guard.IsSlow, _givenUp, token.IsCancellationRequested)).IsEqualTo((false, false, 1, true));
        var second = guard.RunAsync(_ => Task.CompletedTask);
        await Assert.That((_slow, _givenUp)).IsEqualTo((1, 1));
        hangs.SetResult();
        await Task.WhenAll(first, second);
    }

    [Test]
    public async Task ASaveThatEndsByItselfWhenItsTimeIsUp_IsGivenUpOnce()
    {
        var guard = NewGuard();
        var saving = guard.RunAsync(async ct =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
        });

        _time.Advance(SaveGuard.Limit);
        await saving;

        await Assert.That((guard.InFlight, _ended, _givenUp)).IsEqualTo((false, 1, 1));
    }

    [Test]
    public async Task ASaveThatThrows_GivesTheButtonBack_AndTheFailureToTheCaller()
    {
        var guard = NewGuard();

        await Assert.That(() => guard.RunAsync(_ => throw new InvalidOperationException("bad")))
            .Throws<InvalidOperationException>();

        await Assert.That((guard.InFlight, _ended, _givenUp)).IsEqualTo((false, 1, 0));
    }

    [Test]
    public async Task ASaveGivenUpBeforeItIsSlow_DoesNotTurnSlowWhileItStillRuns()
    {
        var guard = NewGuard();
        var hangs = new TaskCompletionSource();
        var first = guard.RunAsync(_ => hangs.Task);
        guard.GiveUp();
        await _firstEnded.Task;

        _time.Advance(SaveGuard.SlowAfter);

        await Assert.That((guard.IsSlow, _slow)).IsEqualTo((false, 0));
        hangs.SetResult();
        await first;
    }

    [Test]
    public async Task TheNextSave_IsNotSlowByTheTimeOfTheOneGivenUp()
    {
        var guard = NewGuard();
        var hangs = new TaskCompletionSource();
        var answer = new TaskCompletionSource();
        var first = guard.RunAsync(_ => hangs.Task);
        _time.Advance(TimeSpan.FromSeconds(1));
        guard.GiveUp();
        await _firstEnded.Task;
        var second = guard.RunAsync(_ => answer.Task);

        _time.Advance(SaveGuard.SlowAfter - TimeSpan.FromSeconds(1));

        await Assert.That((guard.IsSlow, _slow)).IsEqualTo((false, 0));
        hangs.SetResult();
        answer.SetResult();
        await Task.WhenAll(first, second);
    }
}
