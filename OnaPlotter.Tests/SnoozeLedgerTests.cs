using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>What AlarmManagerTests does not show through the manager: the
/// order, the storage and its failures.</summary>
public class SnoozeLedgerTests
{
    private const string StorageKey = "alarmSnoozes.v1";
    private static readonly DateTime Now = TestClock.FixedUtcNow;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Now));
    private readonly RecordingLogger<SnoozeLedger> _log = new();

    private SnoozeLedger NewLedger(IKeyValueStore storage) => new(storage, _time, _log);

    private static SnoozedTarget Target(string key, int minutes) => new(key, key, Now.AddMinutes(minutes));

    [Test]
    public async Task SnoozedTargets_ListTheOneThatEndsFirstInFront()
    {
        var ledger = NewLedger(new InMemoryKv());
        ledger.Add(Target("vessels.late", 20));
        ledger.Add(Target("vessels.soon", 5));

        await Assert.That(ledger.SnoozedTargets.Select(t => t.TargetKey))
            .IsEquivalentTo(new[] { "vessels.soon", "vessels.late" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Load_LeavesOutWhatIsNoSnooze()
    {
        var kv = new InMemoryKv();
        string until = $"\"ExpiresAt\":\"{Now.AddMinutes(5):O}\"";
        kv.Values[StorageKey] =
            $$"""[null,{"TargetKey":"","Label":"",{{until}}},{"TargetKey":"vessels.x","Label":"X",{{until}}},{"TargetKey":"vessels.over","Label":"O","ExpiresAt":"{{Now:O}}"}]""";
        var ledger = NewLedger(kv);

        await Assert.That(await ledger.LoadAsync()).IsTrue();
        await Assert.That(ledger.SnoozedTargets.Select(t => t.TargetKey)).IsEquivalentTo(new[] { "vessels.x" });
        await Assert.That(ledger.SnoozeVersion).IsEqualTo(1);
    }

    [Test]
    [Arguments(null)]
    [Arguments("null")]
    [Arguments("[]")]
    [Arguments("{not-json")]
    public async Task Load_WithNothingStored_ChangesNothing(string? stored)
    {
        var kv = new InMemoryKv();
        if (stored is not null) kv.Values[StorageKey] = stored;
        var ledger = NewLedger(kv);

        await Assert.That(await ledger.LoadAsync()).IsFalse();
        await Assert.That(ledger.SnoozeVersion).IsEqualTo(0);
    }

    public static IEnumerable<Func<Exception>> StorageFaults() =>
    [
        () => new JSException("QuotaExceededError"),
        () => new InvalidOperationException("no browser yet"),
    ];

    [Test]
    [MethodDataSource(nameof(StorageFaults))]
    public async Task Load_FromAStorageThatRefuses_StartsEmptyAndSaysSo(Exception fault)
    {
        var ledger = NewLedger(new RefusingKv(fault));

        await Assert.That(await ledger.LoadAsync()).IsFalse();
        await Assert.That(_log.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(1);
    }

    [Test]
    [MethodDataSource(nameof(StorageFaults))]
    public async Task Save_ToAStorageThatRefuses_KeepsTheSnoozeAndSaysSo(Exception fault)
    {
        var ledger = NewLedger(new RefusingKv(fault));
        ledger.Add(Target("vessels.x", 5));

        await ledger.SaveAsync();

        await Assert.That(ledger.IsSnoozed("vessels.x")).IsTrue();
        await Assert.That(_log.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(1);
    }

    [Test]
    public async Task Sweep_EndsAndStoresWhatHasExpired()
    {
        var kv = new InMemoryKv();
        var ledger = NewLedger(kv);
        ledger.Add(Target("vessels.soon", 5));
        ledger.Add(Target("vessels.late", 20));
        int version = ledger.SnoozeVersion;

        ledger.Sweep(Now.AddMinutes(5).AddTicks(-1));
        await Assert.That(ledger.SnoozeVersion).IsEqualTo(version);

        ledger.Sweep(Now.AddMinutes(5));

        await Assert.That(ledger.SnoozeVersion).IsGreaterThan(version);
        var reloaded = NewLedger(kv);
        await reloaded.LoadAsync();
        await Assert.That(reloaded.SnoozedTargets.Select(t => t.TargetKey)).IsEquivalentTo(new[] { "vessels.late" });
    }

    private sealed class RefusingKv(Exception fault) : InMemoryKv
    {
        public override Task<string?> GetAsync(string key, CancellationToken ct = default) => throw fault;

        public override Task SetAsync(string key, string value, CancellationToken ct = default) => throw fault;
    }
}
