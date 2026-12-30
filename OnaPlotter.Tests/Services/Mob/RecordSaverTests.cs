using OnaPlotter.Services;
using OnaPlotter.Services.Mob;

namespace OnaPlotter.Tests.Services.Mob;

public class RecordSaverTests
{
    /// <summary>Holds every write until the test ends it.</summary>
    private sealed class HeldStorage : IKeyValueStore
    {
        public List<(string? Value, TaskCompletionSource Done)> Writes { get; } = [];
        public string? Stored { get; set; }

        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(Stored);
        public Task SetAsync(string key, string value, CancellationToken ct = default) => Write(value);
        public Task RemoveAsync(string key, CancellationToken ct = default) => Write(null);

        private Task Write(string? value)
        {
            var done = new TaskCompletionSource();
            Writes.Add((value, done));
            return done.Task;
        }
    }

    [Test]
    public async Task Newest_Record_Is_Written_Last_And_One_At_A_Time()
    {
        var storage = new HeldStorage();
        using var saver = new RecordSaver(storage, (_, _) => { });
        saver.Save("k", "1");
        saver.Save("k", "2");
        saver.Save("k", null);
        await Assert.That(storage.Writes.Single().Value).IsEqualTo("1");

        storage.Writes[0].Done.SetResult();
        await Assert.That(storage.Writes.Count).IsEqualTo(2);
        await Assert.That(storage.Writes[1].Value).IsNull();
    }

    [Test]
    public async Task Next_Save_Makes_Up_For_A_Failed_One()
    {
        var storage = new HeldStorage();
        var failed = new List<string>();
        using var saver = new RecordSaver(storage, (key, _) => failed.Add(key));
        saver.Save("k", "1");
        storage.Writes[0].Done.SetException(new InvalidOperationException("full"));
        await Assert.That(failed).IsEquivalentTo(["k"]);
        await Assert.That(storage.Writes.Count).IsEqualTo(1);

        saver.Save("k", "1");
        await Assert.That(storage.Writes.Count).IsEqualTo(2);
    }

    [Test]
    public async Task What_Storage_Holds_Is_Not_Written_Again()
    {
        var storage = new HeldStorage { Stored = "1" };
        using var saver = new RecordSaver(storage, (_, _) => { });
        await Assert.That(await saver.ReadAsync("k")).IsEqualTo("1");
        saver.Save("k", "1");
        await Assert.That(storage.Writes).IsEmpty();
    }

    /// <summary>Holds the first read until the test answers it.</summary>
    private sealed class SlowRead : IKeyValueStore
    {
        public TaskCompletionSource<string?> Read { get; } = new();
        public string? Stored { get; private set; } = "old";
        public bool IsFull { get; set; }

        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Read.Task;

        public Task SetAsync(string key, string value, CancellationToken ct = default)
        {
            if (IsFull) return Task.FromException(new InvalidOperationException("full"));
            Stored = value;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string key, CancellationToken ct = default)
        {
            Stored = null;
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task Removal_During_The_First_Read_Reaches_Storage()
    {
        var storage = new SlowRead();
        using var saver = new RecordSaver(storage, (_, _) => { });
        var read = saver.ReadAsync("k");
        saver.Save("k", null);
        storage.Read.SetResult("old");
        await read;
        await Assert.That(storage.Stored).IsNull();
    }

    [Test]
    public async Task Late_Read_Does_Not_Hide_What_Was_Saved_Meanwhile()
    {
        var storage = new SlowRead();
        using var saver = new RecordSaver(storage, (_, _) => { });
        var read = saver.ReadAsync("k");
        saver.Save("k", "new");
        storage.Read.SetResult("old");
        await read;
        saver.Save("k", "old");
        await Assert.That(storage.Stored).IsEqualTo("old");
    }

    [Test]
    public async Task Late_Read_Is_Not_Believed_After_A_Failed_Save()
    {
        var storage = new SlowRead();
        using var saver = new RecordSaver(storage, (_, _) => { });
        var read = saver.ReadAsync("k");
        saver.Save("k", "a");
        storage.IsFull = true;
        saver.Save("k", "b");
        storage.Read.SetResult("old");
        await read;
        storage.IsFull = false;
        saver.Save("k", "old");
        await Assert.That(storage.Stored).IsEqualTo("old");
    }

    [Test]
    public async Task Record_Newer_Than_The_One_That_Failed_Is_Written_At_Once()
    {
        var storage = new HeldStorage();
        using var saver = new RecordSaver(storage, (_, _) => { });
        saver.Save("k", "1");
        saver.Save("k", "2");
        storage.Writes[0].Done.SetException(new InvalidOperationException("full"));
        await Assert.That(storage.Writes.Select(w => w.Value)).IsEquivalentTo((string?[])["1", "2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task What_Waits_For_An_Earlier_Save_Is_Dropped_With_The_Saver()
    {
        var storage = new HeldStorage();
        var saver = new RecordSaver(storage, (_, _) => { });
        saver.Save("k", "1");
        saver.Save("k", "2");
        saver.Dispose();
        storage.Writes[0].Done.SetResult();
        await Assert.That(storage.Writes.Count).IsEqualTo(1);
    }
}
