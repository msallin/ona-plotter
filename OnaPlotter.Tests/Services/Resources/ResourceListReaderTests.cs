using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;

namespace OnaPlotter.Tests.Services.Resources;

/// <summary>A reader whose owner has a fault: what the store's own nets keep
/// from it. How it reads is in <see cref="ResourceServerTests"/>.</summary>
public class ResourceListReaderTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly RecordingLogger<ResourceListReaderTests> _log = new();
    private readonly HashSet<string> _failed = [];
    private int _reads;

    private ResourceListReader<SignalkRoute> Reader(Func<Task>? fetch = null, Action? onReRead = null, Action? onFailed = null) =>
        new("routes", new ResourceTypeCache<SignalkRoute>("route", _log, ResourceContentEquality.SameStored), async _ =>
        {
            _reads++;
            await (fetch?.Invoke() ?? Task.CompletedTask);
            return new ResourceList<SignalkRoute>();
        }, r => r.Id, _failed, _ => onFailed?.Invoke(), () => 0, () => onReRead?.Invoke(), _log, _time);

    [Test]
    public async Task AReReadWhoseNewsThrows_IsLogged_AndMadeAgainAMinuteLater()
    {
        int told = 0;
        await using var reader = Reader(onReRead: () =>
        {
            if (++told == 1) throw new InvalidOperationException("ours");
        });

        reader.RequestReRead();
        var waiting = reader.ReRead!;
        await Assert.That((_reads, _log.Entries.Count(e => e.Exception?.Message == "ours"))).IsEqualTo((1, 1));

        _time.Advance(TimeSpan.FromSeconds(59));
        await Assert.That(_reads).IsEqualTo(1);
        _time.Advance(TimeSpan.FromSeconds(1));
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That((_reads, told)).IsEqualTo((2, 2));
    }

    [Test]
    public async Task AReadThatWaitsForAnother_IsMade_WhateverThatOneThrew()
    {
        var answer = new TaskCompletionSource();
        await using var reader = Reader(() => answer.Task, onFailed: () =>
        {
            if (_reads == 1) throw new InvalidOperationException("ours");
        });
        var first = reader.ReadAsync(ListAge.Running);
        var second = reader.ReadAsync(ListAge.Anew);

        var refused = answer;
        answer = new TaskCompletionSource();
        answer.SetResult();
        refused.SetException(new HttpRequestException("down"));

        await Assert.That(async () => await first).Throws<InvalidOperationException>();
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That((_reads, reader.HasBeenRead)).IsEqualTo((2, true));
    }

    [Test]
    public async Task HoweverOftenAskedWhileOneWaits_OneReReadRuns()
    {
        var answer = Task.CompletedTask;
        await using var reader = Reader(() => answer);
        reader.RequestReRead();
        reader.RequestReRead();
        reader.RequestReRead();
        var held = new TaskCompletionSource();
        answer = held.Task;

        _time.Advance(TimeSpan.FromMinutes(1));

        var running = reader.ReRead;
        await Assert.That((_reads, running is null)).IsEqualTo((2, false));
        held.SetResult();
        await running!.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task AReadThatWaitedForAnother_IsNotMade_OnceTheReaderIsGone()
    {
        var answer = new TaskCompletionSource();
        var reader = Reader(() => answer.Task);
        var first = reader.ReadAsync(ListAge.Running);
        var second = reader.ReadAsync(ListAge.Anew);

        var disposed = reader.DisposeAsync();
        answer.SetResult();
        await disposed;
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(_reads).IsEqualTo(1);
    }
}
