using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>Mirrors one type of the resource store onto the chart: holds the
/// resources the chart was given and applies batches of changed and removed
/// ids to that list and to what is drawn. The store tells of every id by
/// itself, also of 90 in a row; those fold into one batch
/// (<see cref="CoalescingIdQueue"/>). One failing id is reported and does not
/// stop the rest of its batch.
/// <para>A batch of changes and one of removals can run into each other while
/// the chart is at a call. The store as it is now always wins: a removal asks
/// it before the chart call and a change after it, and what the store
/// takes over later comes with a batch of its own.</para></summary>
/// <param name="what">The type as a failure names it, e.g. "waypoint".</param>
/// <param name="getId">Id of a resource.</param>
/// <param name="lookup">What the store has under an id by now.</param>
/// <param name="redraw">Draws a new or changed resource.</param>
/// <param name="drop">Takes the resource with this id off the chart.</param>
/// <param name="applied">Runs after a batch of changes, and after one of
/// removals with the ids that went, if any did.</param>
/// <param name="report">Is told of a failure and of what failed.</param>
/// <param name="startAfter">No batch is applied before this completes.</param>
public sealed class ResourceMirror<T>(
    string what,
    Func<T, string> getId,
    Func<string, T?> lookup,
    Func<T, Task> redraw,
    Func<string, Task> drop,
    Func<IReadOnlyCollection<string>, Task> applied,
    Action<Exception, string> report,
    Task startAfter) where T : class
{
    private List<T> _items = [];
    private CoalescingIdQueue? _changes, _removals;
    private bool _stopped;

    private CoalescingIdQueue Changes => _changes ??= new(ApplyChangedAsync, startAfter: startAfter);
    private CoalescingIdQueue Removals => _removals ??= new(ApplyRemovedAsync, startAfter: startAfter);

    /// <summary>The resources as the chart was last given them.</summary>
    public IReadOnlyList<T> Items => _items;

    /// <summary>Starts over from a snapshot of the store. Drawing it is the
    /// caller's.</summary>
    public void Load(IEnumerable<T> snapshot) => _items = [.. snapshot];

    public T? Find(string id) => _items.Find(item => getId(item) == id);

    /// <summary>The store has a new version of this id.</summary>
    public void Changed(string id) => Changes.Enqueue(id);

    /// <summary>The store no longer has this id.</summary>
    public void Removed(string id) => Removals.Enqueue(id);

    /// <summary>Completes when the changes told of so far are applied; faults
    /// with what ended their batch.</summary>
    public Task WhenChangedAsync() => Changes.WhenIdleAsync();

    /// <summary>Applies no further batch: the chart is going.</summary>
    public void Stop() => _stopped = true;

    // Takes over what the store has of these ids by now, and draws it. An id
    // it no longer has is left to its removal.
    internal async Task ApplyChangedAsync(string[] ids)
    {
        if (_stopped) return;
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
        await applied([]);
    }

    // Takes these ids out of the list and off the chart. Changes and removals
    // come in batches of their own, so an id that was deleted and created again
    // can have its change applied first: one the store has again stays.
    internal async Task ApplyRemovedAsync(string[] ids)
    {
        if (_stopped) return;
        var gone = new HashSet<string>(ids.Where(id => lookup(id) is null), StringComparer.Ordinal);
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
        if (gone.Count > 0) await applied(gone);
    }

    private async Task DropAsync(string id)
    {
        try { await drop(id); }
        catch (Exception ex) { report(ex, $"Drop {what} {id}"); }
    }
}
