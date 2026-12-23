namespace OnaPlotter.Services;

/// <summary>
/// Abstract key-value persistence. Production uses localStorage via JS interop;
/// tests inject an in-memory fake.
/// </summary>
public interface IKeyValueStore
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task SetAsync(string key, string value, CancellationToken ct = default);
    Task RemoveAsync(string key, CancellationToken ct = default);

    /// <summary>Writes <paramref name="value"/> only while
    /// <paramref name="key"/> still holds exactly <paramref name="expected"/>;
    /// null stands for no value, and as the new one removes the key. False
    /// when it held something else. Stores shared between tabs implement it as
    /// one step (read, compare and write together) so a value another tab
    /// wrote in between survives. This default is the plain read-then-write,
    /// for single-owner stores and test fakes.</summary>
    async Task<bool> ReplaceIfEqualsAsync(string key, string? expected, string? value, CancellationToken ct = default)
    {
        if (await GetAsync(key, ct).ConfigureAwait(false) != expected) return false;
        if (value is null) await RemoveAsync(key, ct).ConfigureAwait(false);
        else await SetAsync(key, value, ct).ConfigureAwait(false);
        return true;
    }
}
