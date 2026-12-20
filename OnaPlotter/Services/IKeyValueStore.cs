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

    /// <summary>Removes <paramref name="key"/> only while it still holds
    /// exactly <paramref name="expected"/>; true when it removed. Stores
    /// shared between tabs implement it as one step (read, compare and
    /// remove together) so a value another tab wrote in between survives.
    /// This default is the plain read-then-remove, for single-owner stores
    /// and test fakes.</summary>
    async Task<bool> RemoveIfEqualsAsync(string key, string expected, CancellationToken ct = default)
    {
        if (await GetAsync(key, ct).ConfigureAwait(false) != expected) return false;
        await RemoveAsync(key, ct).ConfigureAwait(false);
        return true;
    }
}
