using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Resources;

/// <summary>What <see cref="ResourceStore"/> does with a set whatever its type
/// is.</summary>
internal interface IResourceSet : IAsyncDisposable
{
    /// <summary>The type as the server names it, "routes".</summary>
    string ListName { get; }

    /// <summary>Those the server changed to something of no use
    /// (<see cref="ResourceTypeCache{T}.Unusable"/>).</summary>
    IEnumerable<UnusableResource> Unusable { get; }

    /// <inheritdoc cref="ResourceTypeCache{T}.UnusableChanged"/>
    event Action? UnusableChanged;

    /// <summary>Reads the list, not older than <paramref name="age"/>, and
    /// returns what that changed, for the log:
    /// <c>"routes(total=12 +1/~10/-0)"</c>.</summary>
    Task<string> ReadAsync(ListAge age);

    /// <inheritdoc cref="ResourceListReader{T}.ReadOnceAsync"/>
    Task ReadOnceAsync();

    /// <inheritdoc cref="ResourceListReader{T}.ReRead"/>
    Task? ReRead { get; }

    /// <summary>Applies one resource delta: <c>null</c> removes the
    /// entry, the path to a field changes that field of the stored
    /// resource (or has the list read again, when that is not here),
    /// anything else is read exactly as the REST load does. One that cannot be
    /// read (logged per id, never thrown into the delta dispatcher) or drawn is
    /// refused: its earlier version is not what the server has
    /// (<see cref="Unusable"/>). A region is never refused either way: a hazard
    /// alarm must not go on by an outline the server no longer has.</summary>
    void ApplyDelta(string id, JsonElement value);
}

/// <summary>What one type of resource has of its own.</summary>
internal sealed class ResourceType<T> where T : class, IStoredResource
{
    public required ResourceKind Kind { get; init; }

    // The requests of its REST client.
    public required Func<CancellationToken, Task<ResourceList<T>>> GetAll { get; init; }
    public required Func<string, CancellationToken, Task<ApiResult<T>>> Get { get; init; }
    public required Func<string, CancellationToken, Task<ApiResult>> Delete { get; init; }

    /// <summary>Reads the JSON of one, as <see cref="ResourceNormalizer"/>
    /// does.</summary>
    public required Func<JsonElement, T?> Read { get; init; }

    /// <summary>Makes one that was read what the app shows, null when that
    /// cannot be shown (<see cref="ResourceNormalizer"/>).</summary>
    public required Func<string, T, T?> Normalize { get; init; }

    /// <summary>What the helm calls one.</summary>
    public required Func<T, string?> NameOf { get; init; }

    /// <summary>Whether two versions of one are the same.</summary>
    public Func<T, T, bool> IsSame { get; init; } = ResourceContentEquality.SameStored;

    /// <summary>For a type whose last known place must stay on the chart
    /// (<see cref="ResourceTypeCache{T}"/>).</summary>
    public Func<T, bool>? HasPlace { get; init; }
}

/// <summary>
/// The resources of one type: their cache, the reads of their list, the writes
/// to the server and the deltas from it. <see cref="ResourceStore"/> has one
/// per type. Not thread-safe, like the cache.
/// </summary>
internal sealed class ResourceSet<T> : IResourceSet where T : class, IStoredResource
{
    private readonly ResourceType<T> _type;
    private readonly ResourceListReader<T> _lists;
    private readonly ILogger _logger;

    /// <param name="type">The type.</param>
    /// <param name="failedLoads">See <see cref="ResourceListReader{T}"/>, as for
    /// the next three.</param>
    /// <param name="onFailedLoadsUpdated">See there.</param>
    /// <param name="linkAttempt">See there.</param>
    /// <param name="onReRead">See there.</param>
    /// <param name="logger">The log of the store.</param>
    /// <param name="time">The clock of the pauses and limits.</param>
    public ResourceSet(ResourceType<T> type, HashSet<string> failedLoads, Action<string> onFailedLoadsUpdated,
        Func<int> linkAttempt, Action onReRead, ILogger logger, TimeProvider time)
    {
        _type = type;
        _logger = logger;
        (string word, ListName) = type.Kind.Names();
        Cache = new(word, logger, type.IsSame, type.HasPlace);
        _lists = new(ListName, Cache, type.GetAll, r => r.Id, failedLoads, onFailedLoadsUpdated, linkAttempt, onReRead, logger, time);
        Writes = new(_lists, type.Get, type.Delete, time);
    }

    public string ListName { get; }

    public ResourceTypeCache<T> Cache { get; }

    public ResourceWriter<T> Writes { get; }

    /// <inheritdoc cref="ResourceListReader{T}.HasBeenRead"/>
    public bool HasBeenRead => _lists.HasBeenRead;

    public IEnumerable<UnusableResource> Unusable =>
        Cache.Unusable.Select(e => new UnusableResource(Cache.TypeLabel, e.Key,
            _type.NameOf(e.Value) is { Length: > 0 } given ? given : e.Key, Cache.Get(e.Key) is not null));

    public event Action? UnusableChanged
    {
        add => Cache.UnusableChanged += value;
        remove => Cache.UnusableChanged -= value;
    }

    public async Task<string> ReadAsync(ListAge age)
    {
        var counts = await _lists.ReadAsync(age);
        return $"{ListName}(total={Cache.Count} +{counts.Added}/~{counts.Updated}/-{counts.Removed})";
    }

    public Task ReadOnceAsync() => _lists.ReadOnceAsync();

    public Task? ReRead => _lists.ReRead;

    public void ApplyDelta(string id, JsonElement value)
    {
        if (IsField(id, value)) ApplyFieldDelta(id, value);
        else if (value.ValueKind == JsonValueKind.Null) Cache.Remove(id);
        // Clone: the delta's document is the frame's, and the model
        // keeps this JSON (IStoredResource) past the frame.
        else if (ReadOrNull(id, value.Clone()) is { } entry) Cache.Apply(id, entry);
        else Cache.Refuse(id);
    }

    // Whether the id is a path to one field of a resource, not a resource
    // whose id has a dot. A field of the feature may look like a resource:
    // "g1.feature.properties" = { "position": ... }
    private bool IsField(string id, JsonElement value) =>
        id.Contains('.') && Cache.Get(id) is null
        && (id.Contains(".feature.", StringComparison.OrdinalIgnoreCase)
            || (value.Field("feature").ValueKind == JsonValueKind.Undefined
                && value.Field("position").ValueKind == JsonValueKind.Undefined));

    private void ApplyFieldDelta(string id, JsonElement value)
    {
        if (ParentOf(id) is { } parent)
        {
            // Clone: see ApplyDelta.
            var field = new ResourceField(id[(parent.Length + 1)..], value.Clone());
            if (Cache.Change(parent, field, WithFields)) return;
        }
        // It may be the removal of a resource whose id has a dot.
        else if (value.ValueKind == JsonValueKind.Null) Cache.Remove(id);
        // The field alone is no resource, and the rest of it is not here
        // (yet), or of no use.
        _lists.RequestReRead();
    }

    // The cached resource that a path to a field is in.
    // "g1.feature.geometry" -> "g1"
    private string? ParentOf(string path)
    {
        for (int dot = path.LastIndexOf('.'); dot > 0; dot = path.LastIndexOf('.', dot - 1))
        {
            if (Cache.Get(path[..dot]) is not null) return path[..dot];
        }
        return null;
    }

    private T? WithFields(string id, T was, IReadOnlyList<ResourceField> fields)
    {
        JsonElement now;
        try
        {
            // One the app built itself has no JSON to change.
            if (was.Stored is not { } stored) return was;
            now = fields.Aggregate(stored, (json, field) => ResourceBodyMerge.WithField(json, field.Path, field.Value));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // Not what the server has, but it is here: a hazard stays.
            LogUnread(ex, id);
            return was;
        }
        return ReadOrNull(id, now);
    }

    private T? ReadOrNull(string id, JsonElement json)
    {
        try
        {
            // Only the JSON null reads as none, and that is a removal.
            return _type.Normalize(id, _type.Read(json)!);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            LogUnread(ex, id);
            return null;
        }
    }

    private void LogUnread(Exception ex, string id) =>
        _logger.LogWarning(ex, "[resources] {Kind} delta parse failed for id '{Id}'", Cache.TypeLabel, id);

    /// <summary>Ends what runs and starts nothing more.</summary>
    public ValueTask DisposeAsync() => _lists.DisposeAsync();
}
