using Microsoft.JSInterop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Services;

/// <summary>
/// localStorage-backed key-value store. Keys are namespaced with "ona." to
/// avoid collisions with other apps on the same origin.
/// Storage access failures (private browsing, quota exceeded) surface as
/// <see cref="JSException"/> so the caller can decide whether to recover.
/// <see cref="JSDisconnectedException"/> is absorbed: it only fires while
/// the JS runtime is being torn down, when there is no storage left to
/// read from or write to, so reads report "unset" and writes are dropped
/// rather than surfacing in Blazor's error UI during a page teardown.
/// </summary>
public sealed class LocalStorageKeyValueStore : IKeyValueStore
{
    private const string Prefix = "ona.";
    private readonly IJSRuntime _js;
    // keyValueStore.js, imported on first use.
    private IJSObjectReference? _module;

    public LocalStorageKeyValueStore(IJSRuntime js) => _js = js;

    public async ValueTask<string?> GetAsync(string key, CancellationToken ct = default)
    {
        try { return await _js.InvokeAsync<string?>("localStorage.getItem", ct, Prefix + key); }
        catch (JSDisconnectedException) { return null; }
    }

    public async Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        try { await _js.InvokeVoidAsync("localStorage.setItem", ct, Prefix + key, value); }
        catch (JSDisconnectedException) { }
    }

    public async Task RemoveAsync(string key, CancellationToken ct = default)
    {
        try { await _js.InvokeVoidAsync("localStorage.removeItem", ct, Prefix + key); }
        catch (JSDisconnectedException) { }
    }

    /// <summary>One JS call for all keys. Without the module (its file did
    /// not load) the keys are read one by one, so that a stored server URL
    /// or alarm limit still counts.</summary>
    public async Task<string?[]> GetManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
    {
        string[] prefixed = [.. keys.Select(k => Prefix + k)];
        try
        {
            var module = await ModuleAsync(ct);
            return await module.InvokeAsync<string?[]>("getMany", ct, (object)prefixed);
        }
        catch (JSDisconnectedException) { return new string?[prefixed.Length]; }
        catch (JSException)
        {
            var values = new string?[prefixed.Length];
            for (int i = 0; i < values.Length; i++) values[i] = await GetAsync(keys[i], ct);
            return values;
        }
    }

    /// <summary>One JS call reads, compares and writes, so another tab's
    /// write can't land between the two (localStorage calls run to completion
    /// on the page's thread). True, too, when the JS runtime is being torn
    /// down: the write is dropped, and trying again would not help.</summary>
    public async Task<bool> ReplaceIfEqualsAsync(string key, string? expected, string? value, CancellationToken ct = default)
    {
        try
        {
            var module = await ModuleAsync(ct);
            return await module.InvokeAsync<bool>("replaceIfEquals", ct, Prefix + key, expected, value);
        }
        catch (JSDisconnectedException) { return true; }
    }

    private async ValueTask<IJSObjectReference> ModuleAsync(CancellationToken ct) =>
        _module ??= await _js.ImportModuleAsync("./js/keyValueStore.js", ct);

    // Adapt ValueTask<string?> to Task<string?> for IKeyValueStore.
    Task<string?> IKeyValueStore.GetAsync(string key, CancellationToken ct) =>
        GetAsync(key, ct).AsTask();
}
