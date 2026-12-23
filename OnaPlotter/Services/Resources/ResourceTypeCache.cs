using Microsoft.Extensions.Logging;

namespace OnaPlotter.Services.Resources;

/// <summary>
/// The entries of one resource type by id, and the events that tell of their
/// changes. <see cref="ResourceStore"/> has one per type.
///
/// <para><b>Threading</b>: not thread-safe. Mirrors
/// <see cref="ResourceStore"/>'s contract - Blazor WASM is single-
/// threaded, so the lock-free read + mutate-on-event pattern is
/// fine. Snapshots handed out to consumers are safe to iterate
/// even while a mutation lands (the cached <see cref="Snapshot"/>
/// reference is dropped, but the consumer's captured list keeps
/// pointing at its time-of-read content).</para>
/// </summary>
internal sealed class ResourceTypeCache<T> where T : class
{
    private readonly Dictionary<string, T> _byId = new();
    private List<T>? _snapshot;
    private readonly ILogger _logger;
    private readonly string _typeLabel;
    private readonly Func<T, T, bool>? _contentEquals;
    // The ids a delta touched since the running read began (BeginRefresh); null
    // when none runs. What the read brings may be older than these. With the
    // changes to make to it, or null when the delta had the whole entry.
    private Dictionary<string, FieldChanges?>? _touched;
    private readonly Func<T, bool>? _hasPlace;
    private readonly Dictionary<string, T> _unusable = new(StringComparer.Ordinal);
    private bool _isUnusableChanged;
    // The app's own entries that the server may not have yet.
    private readonly HashSet<string> _local = new(StringComparer.Ordinal);
    // The ids the server's list has, while Replace runs.
    private readonly HashSet<string> _listed = new(StringComparer.Ordinal);

    /// <param name="typeLabel">Singular form ("route", "waypoint",
    /// "note", "region") used as the prefix in subscriber-throw
    /// log messages - "[resources] route changed subscriber threw".
    /// Keep it lowercase to match the surrounding log style.</param>
    /// <param name="contentEquals">Optional equality function. When
    /// provided, <see cref="Apply"/> and <see cref="Replace"/> skip the
    /// <see cref="Changed"/> fire if the incoming entry is content-
    /// equal to the cached one. Source-side dedup that suppresses the
    /// reconnect-edge "fire Changed for every cached entry" storm
    /// (otherwise a 90-route boat launches 90 fire-and-forget redraw
    /// tasks per reconnect, blowing the WASM 5 MB stack with "memory
    /// access out of bounds"). Pair with the per-handler coalesce-and-
    /// drain pattern in Map.razor for defence-in-depth.
    /// <para>When null, behaviour matches the pre-dedup contract:
    /// every upsert fires <c>Changed</c>. Tests that don't care about
    /// dedup can omit this argument.</para></param>
    /// <param name="hasPlace">For a type whose last known place must stay on
    /// the chart when an update is of no use: whether an entry has a place.
    /// An update without one is of no use then, either.</param>
    public ResourceTypeCache(
        string typeLabel,
        ILogger logger,
        Func<T, T, bool>? contentEquals = null,
        Func<T, bool>? hasPlace = null)
    {
        _typeLabel = typeLabel;
        _logger = logger;
        _contentEquals = contentEquals;
        _hasPlace = hasPlace;
    }

    public string TypeLabel => _typeLabel;

    /// <summary>Cached snapshot of all entries currently in the cache.
    /// Same identity reference returned across reads until something
    /// mutates the dictionary. See the matching docs on
    /// <see cref="ResourceStore.Routes"/> for the safety contract.</summary>
    public IReadOnlyList<T> Snapshot
    {
        get
        {
            if (_snapshot is { } cached) return cached;
            var s = new List<T>(_byId.Count);
            s.AddRange(_byId.Values);
            _snapshot = s;
            return s;
        }
    }

    public int Count => _byId.Count;

    public T? Get(string id) =>
        _byId.TryGetValue(id, out var v) ? v : null;

    /// <summary>Fires when an entry is created or updated.</summary>
    public event Action<string>? Changed;

    /// <summary>Fires AFTER the entry is dropped from the cache, so a
    /// handler that re-checks via <see cref="Get"/> sees null.</summary>
    public event Action<string>? Removed;

    /// <summary>Fires when the server's version of an entry comes, before it
    /// is in the cache and also when it is equal to the cached one: for every
    /// entry that <see cref="Apply"/> gets, <see cref="Change"/> makes or
    /// <see cref="Replace"/> takes, and for every id that
    /// <see cref="Remove"/> or <see cref="Refuse"/> gets or
    /// <see cref="Replace"/> drops or finds of no use.</summary>
    public event Action<string, ResourceArrival<T>>? Arrived;

    /// <summary>The entries that were here until the server changed them to
    /// something of no use, by id, as they were before. They are out of the
    /// cache, so nothing shows an old version as the current one; of a type
    /// with a place the old one stays. Until a usable version arrives or the
    /// server deletes the entry.</summary>
    public IReadOnlyDictionary<string, T> Unusable => _unusable;

    /// <summary>Fires when <see cref="Unusable"/> changed, or one of its
    /// entries left the cache.</summary>
    public event Action? UnusableChanged;

    /// <summary>Upsert <paramref name="entry"/> under <paramref name="id"/>.
    /// When a content-equality function is configured and the entry is
    /// equal to the cached one, that one stays and there is no
    /// <see cref="Changed"/> fire - servers that re-broadcast the same delta
    /// on reconnect don't trigger a UI repaint. Callers that need an "is this
    /// actually new vs an update" distinction should look at
    /// <see cref="Replace"/> which tracks added / updated / removed
    /// counts.</summary>
    public void Apply(string id, T entry)
    {
        MarkServers(id);
        Arrived?.Invoke(id, new(entry));
        Put(id, entry);
        FireUnusableChanged();
    }

    /// <summary><see cref="Apply"/> for an entry the app made itself. One the
    /// server does not have yet stays, whatever its list says, until the
    /// server had it: listed, in a delta, or by <see cref="Confirm"/>.</summary>
    public void ApplyLocal(string id, T entry)
    {
        if (!_byId.ContainsKey(id)) _local.Add(id);
        _touched?[id] = null;
        Put(id, entry);
        FireUnusableChanged();
    }

    /// <summary>The server took the app's own version of the entry.</summary>
    public void Confirm(string id) => MarkServers(id);

    // The server had the entry, or its removal, now: a list it answers later
    // counts, one that is being read may be older.
    private void MarkServers(string id)
    {
        _local.Remove(id);
        _touched?[id] = null;
    }

    /// <summary>Changes one field of the entry that <paramref name="id"/> has.
    /// The entry <paramref name="apply"/> is given stays as it is. It returns
    /// the new one, null when that is of no use (<see cref="Refuse"/>), or
    /// the same one when the field cannot be changed in it.
    /// False when that is so, when there is no entry to change, or what the
    /// server has of it is not known: only another read of its list
    /// tells.</summary>
    public bool Change(string id, ResourceField field, Func<string, T, IReadOnlyList<ResourceField>, T?> apply)
    {
        if (!_byId.TryGetValue(id, out var entry)) return false;
        if (_touched is { } touched)
        {
            // The rest of the entry may have changed on the server since it
            // was cached: the change goes over what the read brings, too.
            if (!touched.TryGetValue(id, out var changes)) touched[id] = changes = new(id, apply);
            changes?.Add(field);
        }
        // With the change, the old version would pass for the server's.
        if (_unusable.ContainsKey(id)) return false;
        var now = apply(id, entry, [field]);
        if (ReferenceEquals(now, entry)) return false;
        Arrived?.Invoke(id, new(now));
        if (now is not null) Put(id, now);
        else SetAside(id);
        FireUnusableChanged();
        return true;
    }

    // The fields of one entry that changed while its list was read.
    private sealed class FieldChanges(string id, Func<string, T, IReadOnlyList<ResourceField>, T?> apply)
    {
        private readonly List<ResourceField> _fields = [];

        public void Add(ResourceField field)
        {
            _fields.RemoveAll(field.Covers);
            _fields.Add(field);
        }

        public T? ApplyTo(T entry) => apply(id, entry, _fields);
    }

    /// <summary>The server's version of the entry is of no use now; nothing
    /// to do when it was not here (see <see cref="Unusable"/>).</summary>
    public void Refuse(string id)
    {
        MarkServers(id);
        Arrived?.Invoke(id, new(null));
        if (!_byId.ContainsKey(id))
            _logger.LogInformation("[resources] {Type} '{Id}' arrived with data that is of no use", _typeLabel, id);
        SetAside(id);
        FireUnusableChanged();
    }

    private void Put(string id, T entry)
    {
        bool isKnown = _byId.TryGetValue(id, out var existing);
        if (isKnown && _hasPlace is { } hasPlace && hasPlace(existing!) && !hasPlace(entry))
        {
            SetAside(id);
            return;
        }
        _isUnusableChanged |= _unusable.Remove(id);
        // The known one stays, so that what was derived from it still holds.
        // Only the server's stamps can differ, which nothing reads.
        if (isKnown && _contentEquals?.Invoke(existing!, entry) == true) return;
        _byId[id] = entry;
        _snapshot = null;
        Fire(Changed, id, "changed");
    }

    private void SetAside(string id)
    {
        if (!_byId.TryGetValue(id, out var last) || !_unusable.TryAdd(id, last)) return;
        _logger.LogWarning("[resources] {Type} '{Id}' was changed to data that is of no use", _typeLabel, id);
        _isUnusableChanged = true;
        if (_hasPlace is null) Drop(id);
    }

    private bool Drop(string id)
    {
        if (!_byId.Remove(id)) return false;
        _snapshot = null;
        Fire(Removed, id, "removed");
        return true;
    }

    /// <summary>Drop the entry. Returns true if the cache had it (so
    /// the caller can short-circuit downstream work for unknown ids).</summary>
    public bool Remove(string id)
    {
        MarkServers(id);
        Arrived?.Invoke(id, new(null, IsGone: true));
        return Forget(id);
    }

    private bool Forget(string id)
    {
        _isUnusableChanged |= _unusable.Remove(id);
        bool wasHere = Drop(id);
        FireUnusableChanged();
        return wasHere;
    }

    /// <summary>Stands for the refresh under way; null without one. For
    /// <see cref="ApplyRead"/>.</summary>
    public object? CurrentRefresh => _touched;

    /// <summary>Takes the answer to a request for one entry, null when the
    /// server has none. A list asked for later stands over it; it stands over
    /// a list asked for earlier. <see cref="Arrived"/> does not fire: the one
    /// who asked has the answer.</summary>
    /// <param name="id">The entry's id.</param>
    /// <param name="entry">The answer.</param>
    /// <param name="askedDuring"><see cref="CurrentRefresh"/> when it was
    /// asked for.</param>
    public void ApplyRead(string id, T? entry, object? askedDuring)
    {
        if (ReferenceEquals(_touched, askedDuring)) MarkServers(id);
        if (entry is null)
        {
            Forget(id);
            return;
        }
        Put(id, entry);
        FireUnusableChanged();
    }

    /// <summary>A read of the server's list starts. Its answer may be from
    /// before a delta that arrives while it runs, so <see cref="Replace"/>
    /// leaves every id touched from here on as the delta left it, or repeats
    /// a <see cref="Change"/> on what the server answered: when that has no
    /// such entry, it was deleted before the delta could tell. One read
    /// at a time; <see cref="Replace"/> or <see cref="AbandonRefresh"/> ends
    /// it.</summary>
    public void BeginRefresh() => _touched = new(StringComparer.Ordinal);

    /// <summary>The read failed: no list will come.</summary>
    public void AbandonRefresh() => _touched = null;

    /// <summary>Reconcile the cache against a fresh server snapshot.
    /// Upserts every entry whose id selector returns non-empty, then removes
    /// those that are neither in <paramref name="fresh"/> nor in
    /// <paramref name="unusable"/>, the ids the server has with data of no
    /// use (<see cref="Refuse"/>). An id that a delta set whole since
    /// <see cref="BeginRefresh"/> stays, see there, and so does one the server
    /// never had (<see cref="ApplyLocal"/>).
    /// Returns the per-bucket count breakdown so the caller can log a
    /// "+A/~U/-R" reconcile summary.</summary>
    public ReplaceCounts Replace(
        IEnumerable<T> fresh,
        Func<T, string?> idSelector,
        IReadOnlySet<string>? unusable = null)
    {
        var touched = _touched;
        _touched = null;
        _listed.Clear();
        int added = 0, updated = 0;
        bool isUncertain = false;
        foreach (var read in fresh)
        {
            var id = idSelector(read);
            if (string.IsNullOrEmpty(id)) continue;
            _listed.Add(id);
            T? entry = read;
            if (touched is not null && touched.TryGetValue(id, out var change))
            {
                if (change is null) continue;
                entry = change.ApplyTo(read);
                isUncertain |= entry is null || ReferenceEquals(entry, read);
            }
            if (_byId.ContainsKey(id)) updated++;
            else added++;
            Arrived?.Invoke(id, new(entry));
            if (entry is not null) Put(id, entry);
            else SetAside(id);
        }
        foreach (var id in unusable ?? s_none)
        {
            _listed.Add(id);
            FieldChanges? change = null;
            bool isTouched = touched?.TryGetValue(id, out change) == true;
            if (isTouched && change is null) continue;
            // The field that changed may be what it lacked.
            isUncertain |= isTouched;
            Arrived?.Invoke(id, new(null));
            SetAside(id);
        }
        _local.ExceptWith(_listed);

        // A change of one field does not keep the entry: it may be of a
        // time before the delete.
        bool IsGone(string id) => !_listed.Contains(id) && !_local.Contains(id)
            && !(touched is not null && touched.TryGetValue(id, out var change) && change is null);
        // Lazy: nothing to remove is the common case.
        List<string>? gone = null;
        foreach (var id in _byId.Keys)
        {
            if (IsGone(id)) (gone ??= []).Add(id);
        }
        foreach (var id in _unusable.Keys)
        {
            if (IsGone(id)) _isUnusableChanged |= _unusable.Remove(id);
        }
        foreach (var id in gone ?? [])
        {
            Arrived?.Invoke(id, new(null, IsGone: true));
            Drop(id);
        }
        FireUnusableChanged();
        return new ReplaceCounts(added, updated, gone?.Count ?? 0, isUncertain);
    }

    private static readonly IReadOnlySet<string> s_none = new HashSet<string>();

    // Once at the end of what changed it, however many entries that were.
    private void FireUnusableChanged()
    {
        if (!_isUnusableChanged) return;
        _isUnusableChanged = false;
        foreach (var handler in Delegate.EnumerateInvocationList(UnusableChanged))
        {
            try { handler(); }
            catch (Exception ex) { LogThrew(ex, "unusable"); }
        }
    }

    // One by one: a subscriber that throws must not keep the news from the
    // others, such as the hazard alarm.
    private void Fire(Action<string>? handlers, string id, string action)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(id); }
            catch (Exception ex) { LogThrew(ex, action); }
        }
    }

    private void LogThrew(Exception ex, string action) =>
        _logger.LogWarning(ex, "[resources] {Type} {Action} subscriber threw", _typeLabel, action);

    /// <summary>Per-type reconcile breakdown. "added" = id wasn't in
    /// the cache before the reconcile; "updated" = id was already there
    /// (replaced unless its content is equal); "removed" = id was in the
    /// cache but not in the fresh list. "uncertain" = a field that changed
    /// while the list was read does not go into what the list has, or makes
    /// it of no use, which the server's own version may not be: only another
    /// read tells.</summary>
    public readonly record struct ReplaceCounts(int Added, int Updated, int Removed, bool IsUncertain);
}

/// <summary>What came from the server for one resource: its version now, null
/// when that is of no use or the server has none.</summary>
/// <param name="Value">The version.</param>
/// <param name="IsGone">Whether the server has none any more.</param>
internal readonly record struct ResourceArrival<T>(T? Value, bool IsGone = false) where T : class;

/// <summary>One field of a resource that changed, by its path in the resource;
/// a null value takes it out. <c>"feature.properties.isHazard" = true</c></summary>
internal readonly record struct ResourceField(string Path, System.Text.Json.JsonElement Value)
{
    /// <summary>Whether nothing is left of an earlier change of
    /// <paramref name="earlier"/> after this one.</summary>
    public bool Covers(ResourceField earlier) =>
        earlier.Path.StartsWith(Path, StringComparison.OrdinalIgnoreCase)
        && (earlier.Path.Length == Path.Length || earlier.Path[Path.Length] == '.');
}
