using Microsoft.JSInterop;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>Dictionary-backed <see cref="IKeyValueStore"/>.</summary>
internal class InMemoryKv : IKeyValueStore
{
    public Dictionary<string, string> Values { get; } = [];

    public virtual Task<string?> GetAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(Values.GetValueOrDefault(key));

    public virtual Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        Values[key] = value;
        return Task.CompletedTask;
    }

    public virtual Task RemoveAsync(string key, CancellationToken ct = default)
    {
        Values.Remove(key);
        return Task.CompletedTask;
    }
}

/// <summary>Records every read and write, in order.</summary>
internal sealed class RecordingKv : InMemoryKv
{
    public List<string> Reads { get; } = [];
    public List<(string Key, string Value)> Writes { get; } = [];

    public override Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        Reads.Add(key);
        return base.GetAsync(key, ct);
    }

    public override Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        Writes.Add((key, value));
        return base.SetAsync(key, value, ct);
    }
}

/// <summary>A storage with no room left: writes fail, reads and removals
/// work. Private browsing in Safari behaves the same.</summary>
internal sealed class FullKv : InMemoryKv
{
    public override Task SetAsync(string key, string value, CancellationToken ct = default) =>
        throw new JSException("QuotaExceededError");
}
