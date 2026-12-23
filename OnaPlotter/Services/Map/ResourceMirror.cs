using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>Mirrors one type of the resource store onto the chart: holds the
/// resources the chart was given and applies batches of changed and removed
/// ids to that list and to what is drawn. One failing id is reported and does
/// not stop the rest of its batch.
/// <para>A batch of changes and one of removals can run into each other while
/// the chart is at a call. The store as it is now always wins: a removal asks
/// it before the chart call and a change after it, and what the store
/// takes over later comes with a batch of its own.</para></summary>
/// <param name="what">The type as a failure names it, e.g. "waypoint".</param>
/// <param name="getId">Id of a resource.</param>
/// <param name="redraw">Draws a new or changed resource.</param>
/// <param name="drop">Takes the resource with this id off the chart.</param>
/// <param name="report">Is told of a failure and of what failed.</param>
public sealed class ResourceMirror<T>(
    string what,
    Func<T, string> getId,
    Func<T, Task> redraw,
    Func<string, Task> drop,
    Action<Exception, string> report) where T : class
{
    private List<T> _items = [];

    /// <summary>The resources as the chart was last given them.</summary>
    public IReadOnlyList<T> Items => _items;

    /// <summary>Starts over from a snapshot of the store. Drawing it is the
    /// caller's.</summary>
    public void Load(IEnumerable<T> snapshot) => _items = [.. snapshot];

    public T? Find(string id) => _items.Find(item => getId(item) == id);

    /// <summary>Takes over what <paramref name="lookup"/> has of these ids by
    /// now, and draws it. An id it no longer has is left to its
    /// removal.</summary>
    public async Task ApplyChangedAsync(string[] ids, Func<string, T?> lookup)
    {
        // One index per batch keeps a reconnect storm O(N+M).
        var indexById = IdIndex.Build(_items, getId);
        foreach (var id in ids)
        {
            if (lookup(id) is not { } item) continue;
            IdIndex.Upsert(_items, id, item, getId, indexById);
            try { await redraw(item); }
            catch (Exception ex) { report(ex, $"Apply {what} change {id}"); }
            // Deleted meanwhile: its removal may have come before the drawing.
            if (lookup(id) is null) await DropAsync(id);
        }
    }

    /// <summary>Takes these ids out of the list and off the chart, and returns
    /// the ones that went. Changes and removals come in batches of their own,
    /// so an id that was deleted and created again can have its change applied
    /// first: one that <paramref name="lookup"/> has again stays.</summary>
    public async Task<IReadOnlyCollection<string>> ApplyRemovedAsync(string[] ids, Func<string, T?> lookup)
    {
        var gone = new HashSet<string>(ids.Where(id => lookup(id) is null), StringComparer.Ordinal);
        if (gone.Count == 0) return gone;

        _items.RemoveAll(item => gone.Contains(getId(item)));
        foreach (var id in gone.ToArray())
        {
            // Created again while an earlier one was taken off the chart.
            if (lookup(id) is not null)
            {
                gone.Remove(id);
                continue;
            }
            await DropAsync(id);
        }
        return gone;
    }

    private async Task DropAsync(string id)
    {
        try { await drop(id); }
        catch (Exception ex) { report(ex, $"Drop {what} {id}"); }
    }
}
