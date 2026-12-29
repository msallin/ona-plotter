using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services.Mob;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Services.Mob;

public class MobRetryTests
{
    private readonly FakeTimeProvider _clock = new();
    private readonly MobRetry _retry;
    private readonly List<int> _attempts = [];

    public MobRetryTests() => _retry = new MobRetry(_clock, NullLogger.Instance);

    private Task<bool> Fail(int attempt)
    {
        _attempts.Add(attempt);
        return Task.FromResult(false);
    }

    [Test]
    public async Task Waits_Longer_Each_Time_Up_To_A_Minute_And_Never_Gives_Up()
    {
        using var end = new CancellationTokenSource();
        var run = _retry.RunAsync("test", Fail, end.Token);
        int made = 1;
        foreach (int seconds in (int[])[1, 2, 5, 10, 30, 60, 60, 60])
        {
            await Assert.That(_attempts.Count).IsEqualTo(made);
            _clock.Advance(TimeSpan.FromSeconds(seconds - 0.5));
            await Assert.That(_attempts.Count).IsEqualTo(made);
            _clock.Advance(TimeSpan.FromSeconds(0.5));
            made++;
        }
        await Assert.That(_attempts).IsEquivalentTo(Enumerable.Range(1, made), CollectionOrdering.Matching);

        end.Cancel();
        await Assert.That(run.IsCompletedSuccessfully).IsTrue();
        await Assert.That(_attempts.Count).IsEqualTo(made);
    }

    [Test]
    public async Task Now_Ends_The_Wait_And_Starts_From_The_First_Pace()
    {
        using var end = new CancellationTokenSource();
        _ = _retry.RunAsync("test", Fail, end.Token);
        _clock.Advance(TimeSpan.FromSeconds(1));
        _retry.Now();
        _clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(_attempts).IsEquivalentTo([1, 2, 1, 2], CollectionOrdering.Matching);
        end.Cancel();
    }

    [Test]
    public async Task Now_During_An_Attempt_That_Fails_Repeats_It_At_Once()
    {
        var answer = new TaskCompletionSource<bool>();
        var run = _retry.RunAsync("test", attempt =>
        {
            _attempts.Add(attempt);
            return _attempts.Count == 1 ? answer.Task : Task.FromResult(true);
        }, CancellationToken.None);
        _retry.Now();
        await Assert.That(_attempts.Count).IsEqualTo(1);
        answer.SetResult(false);
        await Assert.That(_attempts.Count).IsEqualTo(2);
        await Assert.That(run.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task Attempt_That_Throws_Is_Repeated_Unless_Cancelled()
    {
        using var end = new CancellationTokenSource();
        bool last = false;
        var run = _retry.RunAsync("test", attempt =>
        {
            _attempts.Add(attempt);
            if (last) end.Cancel();
            throw new InvalidOperationException("attempt");
        }, end.Token);
        last = true;
        _clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(_attempts).IsEquivalentTo([1, 2], CollectionOrdering.Matching);
        await Assert.That(run.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task Wait_First_Makes_The_First_Attempt_After_The_First_Wait()
    {
        var run = _retry.RunAsync("test", attempt =>
        {
            _attempts.Add(attempt);
            return Task.FromResult(true);
        }, CancellationToken.None, waitFirst: true);
        await Assert.That(_attempts).IsEmpty();
        _clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(_attempts.Count).IsEqualTo(1);
        await Assert.That(run.IsCompletedSuccessfully).IsTrue();
    }
}
