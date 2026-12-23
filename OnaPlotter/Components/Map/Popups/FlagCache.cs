namespace OnaPlotter.Components.Map.Popups;

/// <summary>
/// Which flag images loaded and which the server does not have, by URL, for
/// the <see cref="Capacity"/> last used (<c>aisLayer.js</c>
/// <c>flagSettledCache</c>): a popup opened again shows its flag at once, and
/// a missing one is not asked for again. The images are the browser's cache's.
/// </summary>
public sealed class FlagCache
{
    /// <summary><c>FLAG_CACHE_MAX</c>.</summary>
    public const int Capacity = 200;

    private readonly Dictionary<string, LinkedListNode<(string Url, bool Loaded)>> _byUrl = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Url, bool Loaded)> _lastUsedFirst = new();

    /// <summary>True when the image loaded, false when it failed, null when
    /// neither is known. Counts as a use.</summary>
    public bool? Find(string url)
    {
        if (!_byUrl.TryGetValue(url, out var node)) return null;
        _lastUsedFirst.Remove(node);
        _lastUsedFirst.AddFirst(node);
        return node.Value.Loaded;
    }

    /// <summary>Notes that the image loaded or failed.</summary>
    public void Set(string url, bool loaded)
    {
        if (_byUrl.Remove(url, out var known)) _lastUsedFirst.Remove(known);
        _byUrl[url] = _lastUsedFirst.AddFirst((url, loaded));
        if (_byUrl.Count <= Capacity) return;
        _byUrl.Remove(_lastUsedFirst.Last!.Value.Url);
        _lastUsedFirst.RemoveLast();
    }
}
