using Bunit;
using Microsoft.JSInterop;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the Prefix + JS-interop contract of LocalStorageKeyValueStore.
/// The store is thin but safety-critical: every persisted setting
/// (night mode, chart order, anchor radius, draft, polar CSV) lives
/// under the "ona." namespace so the wrong prefix silently orphans
/// a user's configuration.
/// </summary>
public class LocalStorageKeyValueStoreTests
{
    [Test]
    public async Task GetAsync_Prefixes_Key_And_Calls_GetItem()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.JSInterop.Setup<string?>("localStorage.getItem", "ona.nightMode")
            .SetResult("true");
        var store = new LocalStorageKeyValueStore(ctx.JSInterop.JSRuntime);

        var value = await store.GetAsync("nightMode");

        await Assert.That(value).IsEqualTo("true");
        // bUnit throws if the setup didn't match, so reaching here
        // already confirms the "ona.nightMode" prefix was passed.
    }

    [Test]
    public async Task GetAsync_Returns_Null_When_Unset()
    {
        // JS localStorage.getItem returns null for unknown keys. The
        // wrapper must surface that as C# null so the caller can fall
        // back to a default rather than blow up parsing "null" as a
        // double or bool.
        using var ctx = new Bunit.BunitContext();
        ctx.JSInterop.Setup<string?>("localStorage.getItem", "ona.nope").SetResult(null);
        var store = new LocalStorageKeyValueStore(ctx.JSInterop.JSRuntime);

        await Assert.That(await store.GetAsync("nope")).IsNull();
    }

    [Test]
    public async Task SetAsync_Prefixes_Key_And_Forwards_Value()
    {
        // Capture the invocation via the setup's matcher so we can assert
        // the args the wrapper forwarded. SetVoidResult() completes the
        // handler - without it the InvokeVoidAsync task stays pending
        // and await hangs forever (bUnit 1.x semantics: a Setup with no
        // SetResult / SetVoidResult / SetException never fires).
        using var ctx = new Bunit.BunitContext();
        object?[]? captured = null;
        ctx.JSInterop.SetupVoid("localStorage.setItem", i =>
        {
            captured = i.Arguments.ToArray();
            return true;
        }).SetVoidResult();
        var store = new LocalStorageKeyValueStore(ctx.JSInterop.JSRuntime);

        await store.SetAsync("depthAlarmThreshold", "3.5");

        await Assert.That(captured).IsNotNull();
        await Assert.That(captured!.Length).IsEqualTo(2);
        await Assert.That((string?)captured[0]).IsEqualTo("ona.depthAlarmThreshold");
        await Assert.That((string?)captured[1]).IsEqualTo("3.5");
    }

    [Test]
    public async Task RemoveAsync_Prefixes_Key_And_Calls_RemoveItem()
    {
        using var ctx = new Bunit.BunitContext();
        object?[]? captured = null;
        ctx.JSInterop.SetupVoid("localStorage.removeItem", i =>
        {
            captured = i.Arguments.ToArray();
            return true;
        }).SetVoidResult();
        var store = new LocalStorageKeyValueStore(ctx.JSInterop.JSRuntime);

        await store.RemoveAsync("gone");

        await Assert.That(captured).IsNotNull();
        await Assert.That((string?)captured![0]).IsEqualTo("ona.gone");
    }

    [Test]
    public async Task JsException_Propagates_So_Caller_Can_Recover()
    {
        // LocalStorage throws in private-browsing mode or when quota is
        // exhausted. AppSettingsService.Save() has a catch that swallows
        // JSException; if the KV store silently swallowed too we'd never
        // know a setting failed to persist.
        using var ctx = new Bunit.BunitContext();
        ctx.JSInterop.SetupVoid("localStorage.setItem", "ona.x", "y")
            .SetException(new JSException("quota exceeded"));
        var store = new LocalStorageKeyValueStore(ctx.JSInterop.JSRuntime);

        await Assert.That(async () => await store.SetAsync("x", "y")).Throws<JSException>();
    }

    [Test]
    public async Task GetAsync_Returns_Null_When_Js_Runtime_Disconnected()
    {
        // Page teardown: the JS runtime is gone. A settings load racing
        // the teardown must read as "unset" instead of throwing into
        // Blazor's error UI.
        using var ctx = new Bunit.BunitContext();
        ctx.JSInterop.Setup<string?>("localStorage.getItem", "ona.k")
            .SetException(new JSDisconnectedException("gone"));
        var store = new LocalStorageKeyValueStore(ctx.JSInterop.JSRuntime);

        await Assert.That(await store.GetAsync("k")).IsNull();
    }

    [Test]
    public async Task SetAsync_Swallows_Js_Runtime_Disconnected()
    {
        // A settings save fired from a component's dispose path lands
        // after the runtime is gone; there is nowhere to persist to.
        using var ctx = new Bunit.BunitContext();
        ctx.JSInterop.SetupVoid("localStorage.setItem", "ona.x", "y")
            .SetException(new JSDisconnectedException("gone"));
        var store = new LocalStorageKeyValueStore(ctx.JSInterop.JSRuntime);

        await Assert.That(async () => await store.SetAsync("x", "y")).ThrowsNothing();
    }

    [Test]
    public async Task RemoveAsync_Swallows_Js_Runtime_Disconnected()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.JSInterop.SetupVoid("localStorage.removeItem", "ona.x")
            .SetException(new JSDisconnectedException("gone"));
        var store = new LocalStorageKeyValueStore(ctx.JSInterop.JSRuntime);

        await Assert.That(async () => await store.RemoveAsync("x")).ThrowsNothing();
    }

    [Test]
    public async Task IKeyValueStore_GetAsync_Interface_Adapts_To_Task()
    {
        // The interface returns Task<string?>; the concrete class exposes
        // ValueTask<string?>. The explicit interface impl bridges; this
        // pins that nothing broke the adaptation.
        using var ctx = new Bunit.BunitContext();
        ctx.JSInterop.Setup<string?>("localStorage.getItem", "ona.k").SetResult("v");
        IKeyValueStore store = new LocalStorageKeyValueStore(ctx.JSInterop.JSRuntime);

        await Assert.That(await store.GetAsync("k")).IsEqualTo("v");
    }

    [Test]
    public async Task GetManyAsync_Is_One_Module_Call_With_The_Prefixed_Keys()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.JSInterop.SetupModule("./js/keyValueStore.js")
            .Setup<string?[]>("getMany", call =>
                call.Arguments is [string[] and ["ona.theme.v1", "ona.gone.v1"]])
            .SetResult(["dark", null]);
        var store = new LocalStorageKeyValueStore(ctx.JSInterop.JSRuntime);

        var values = await store.GetManyAsync(["theme.v1", "gone.v1"]);

        await Assert.That(values).IsEquivalentTo(new[] { "dark", null }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task GetManyAsync_Reads_One_By_One_When_The_Module_Does_Not_Load()
    {
        var store = new LocalStorageKeyValueStore(new StorageWithoutModules());

        var values = await store.GetManyAsync(["theme.v1", "gone.v1"]);

        await Assert.That(values).IsEquivalentTo(new[] { "dark", null }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    private sealed class StorageWithoutModules : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => Browser.Answer<T>(identifier, args);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken ct, object?[]? args) => Browser.Answer<T>(identifier, args);

        // Kept off the interop type for the BL0016 analyzer.
        private static class Browser
        {
            public static ValueTask<T> Answer<T>(string identifier, object?[]? args) => identifier == "import"
                ? throw new JSException("404")
                : ValueTask.FromResult((T)(object?)((string?)args![0] == "ona.theme.v1" ? "dark" : null)!);
        }
    }

    [Test]
    public async Task GetManyAsync_With_Blocked_Storage_Throws_Like_A_Single_Read()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.JSInterop.SetupModule("./js/keyValueStore.js")
            .Setup<string?[]>("getMany", _ => true).SetException(new JSException("SecurityError"));
        ctx.JSInterop.Setup<string?>("localStorage.getItem", _ => true).SetException(new JSException("SecurityError"));
        var store = new LocalStorageKeyValueStore(ctx.JSInterop.JSRuntime);

        await Assert.That(async () => await store.GetManyAsync(["theme.v1"])).Throws<JSException>();
    }

    [Test]
    public async Task GetManyAsync_Returns_Nulls_When_Js_Runtime_Disconnected()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.JSInterop.SetupModule("./js/keyValueStore.js")
            .Setup<string?[]>("getMany", _ => true).SetException(new JSDisconnectedException("gone"));
        var store = new LocalStorageKeyValueStore(ctx.JSInterop.JSRuntime);

        var values = await store.GetManyAsync(["theme.v1", "gone.v1"]);

        await Assert.That(values).IsEquivalentTo(new string?[] { null, null });
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ReplaceIfEqualsAsync_Is_One_Module_Call_With_The_Prefixed_Key(bool isReplaced)
    {
        // Compare and write happen together in keyValueStore.js, so a value
        // another tab wrote in between can't be lost by mistake.
        using var ctx = new Bunit.BunitContext();
        var module = ctx.JSInterop.SetupModule("./js/keyValueStore.js");
        module.Setup<bool>("replaceIfEquals", "ona.anchor.incompleteSince.v1", "{\"x\":1}", null).SetResult(isReplaced);
        var store = new LocalStorageKeyValueStore(ctx.JSInterop.JSRuntime);

        await Assert.That(await store.ReplaceIfEqualsAsync("anchor.incompleteSince.v1", "{\"x\":1}", null)).IsEqualTo(isReplaced);
    }

    [Test]
    public async Task ReplaceIfEqualsAsync_Is_Not_Tried_Again_When_Js_Runtime_Disconnected()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.JSInterop.SetupModule("./js/keyValueStore.js")
            .Setup<bool>("replaceIfEquals", _ => true).SetException(new JSDisconnectedException("gone"));
        var store = new LocalStorageKeyValueStore(ctx.JSInterop.JSRuntime);

        await Assert.That(await store.ReplaceIfEqualsAsync("k", null, "v")).IsTrue();
    }
}
