using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>What a store of one owner does where the shared one has a step of
/// its own.</summary>
public class IKeyValueStoreTests
{
    [Test]
    [Arguments("mine", "mine", "next", true, "next")]
    [Arguments("mine", "mine", null, true, null)]
    [Arguments(null, null, "next", true, "next")]
    [Arguments("theirs", "mine", "next", false, "theirs")]
    [Arguments("theirs", null, null, false, "theirs")]
    public async Task ReplaceIfEquals_WritesOnlyOverTheExpectedValue(
        string? held, string? expected, string? value, bool replaced, string? then)
    {
        var kv = new InMemoryKv();
        IKeyValueStore store = kv;
        if (held is not null) await store.SetAsync("k", held);

        await Assert.That(await store.ReplaceIfEqualsAsync("k", expected, value)).IsEqualTo(replaced);

        await Assert.That(kv.Values.GetValueOrDefault("k")).IsEqualTo(then);
    }
}
