namespace OnaPlotter.Services.Mob;

/// <summary>
/// Reads and saves records of the browser's storage without anyone waiting
/// for a save: storage only matters to the next session, and one that is
/// full, blocked or hangs must not hold up an alarm in this one.
/// <para>One write per key is out at a time. When it is done, the newest
/// record follows and those in between are left out, so an older one never
/// replaces a newer one. What storage holds already is not written
/// again.</para>
/// </summary>
/// <param name="onSaveFailed">Told the key of a save that failed. The next
/// save of that key makes up for it.</param>
internal sealed class RecordSaver(IKeyValueStore kv, Action<string, Exception> onSaveFailed) : IDisposable
{
    private sealed class Slot
    {
        /// <summary>What storage holds: null for no record,
        /// <see cref="Unknown"/> before the first read or write and after a
        /// failure.</summary>
        public string? Saved = Unknown;
        public string? Wanted;
        public bool IsWriting;
        /// <summary>A save was asked for, so a read may tell what was there
        /// before it.</summary>
        public bool WasWritten;
    }

    private const string Unknown = "";

    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>The record under <paramref name="key"/>, null for none.
    /// Throws what the storage throws.</summary>
    public async Task<string?> ReadAsync(string key, CancellationToken ct = default)
    {
        var slot = SlotOf(key);
        string? found = Unknown;
        try { return found = await kv.GetAsync(key, ct).ConfigureAwait(false); }
        finally
        {
            if (!slot.WasWritten) slot.Saved = found;
        }
    }

    /// <summary>Saves <paramref name="json"/>, or removes the record when
    /// that is null. Never throws.</summary>
    public void Save(string key, string? json)
    {
        var slot = SlotOf(key);
        slot.Wanted = json;
        if (!slot.IsWriting) _ = WriteAsync(key, slot);
    }

    private async Task WriteAsync(string key, Slot slot)
    {
        slot.IsWriting = slot.WasWritten = true;
        while (!_disposed && slot.Wanted != slot.Saved)
        {
            var json = slot.Wanted;
            try
            {
                if (json is null) await kv.RemoveAsync(key).ConfigureAwait(false);
                else await kv.SetAsync(key, json).ConfigureAwait(false);
                slot.Saved = json;
            }
            catch (Exception ex)
            {
                slot.Saved = Unknown;
                onSaveFailed(key, ex);
                if (slot.Wanted == json) break;
            }
        }
        slot.IsWriting = false;
    }

    private Slot SlotOf(string key)
    {
        if (!_slots.TryGetValue(key, out var slot)) _slots[key] = slot = new();
        return slot;
    }

    /// <summary>Drops what still waits for an earlier save.</summary>
    public void Dispose() => _disposed = true;
}
