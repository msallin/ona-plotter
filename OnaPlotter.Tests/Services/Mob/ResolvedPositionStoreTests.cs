using OnaPlotter.Services.Mob;

namespace OnaPlotter.Tests.Services.Mob;

/// <summary>What the store makes of a record it did not write itself.
/// MobServiceTests has it over a reload.</summary>
public class ResolvedPositionStoreTests
{
    private static async Task<ResolvedPositionStore> LoadedFrom(string stored)
    {
        var kv = new InMemoryKv();
        kv.Values[ResolvedPositionStore.StorageKey] = stored;
        var store = new ResolvedPositionStore(kv);
        await store.LoadAsync();
        return store;
    }

    [Test]
    public async Task Position_Without_Its_Mob_Costs_None_Of_The_Others()
    {
        var store = await LoadedFrom(
            """[{"Latitude":1,"Longitude":2},{"ServerId":"","Latitude":1,"Longitude":2},{"ServerId":"a","Latitude":54.5,"Longitude":10.2}]""");
        await Assert.That(store.TryGet("", out _, out _)).IsFalse();
        await Assert.That(store.TryGet("a", out double lat, out double lon)).IsTrue();
        await Assert.That((lat, lon)).IsEqualTo((54.5, 10.2));
    }

    [Test]
    public async Task Record_Of_Nothing_Leaves_A_Store_That_Works()
    {
        var store = await LoadedFrom("null");
        store.Save("a", 54.5, 10.2);
        await Assert.That(store.TryGet("a", out _, out _)).IsTrue();
    }
}
