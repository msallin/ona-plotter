using OnaPlotter.Models;

namespace OnaPlotter.Services.Radar;

/// <summary>
/// The radars the manager publishes, and the rule by which their live fields
/// are merged. Status, range and antenna offset each carry the instant they
/// were known (a REST value: when its read started; a stream value: its
/// Signal K timestamp), and the newest wins. A value nothing confirmed for
/// <see cref="RadarOverlayManager.StreamLiveWindow"/> stops counting unless
/// the stream covers that radar.
/// <para>No I/O and no clock: beside the <see cref="RadarStateStore"/> it
/// knows only what the caller hands in. <see cref="Radars"/> is replaced on
/// every change, never mutated.</para>
/// </summary>
internal sealed class RadarRoster(RadarStateStore store)
{
    private List<RadarInfo> _radars = [];
    // When each published radar's live fields were known.
    private readonly Dictionary<string, FieldTimes> _fieldTimes = new(StringComparer.Ordinal);
    // The store entry each radar last merged, so a stream pass merges
    // only the entries that changed since.
    private readonly Dictionary<string, RadarLiveEntry> _mergedEntries = new(StringComparer.Ordinal);
    // The stream's losses when the last /state read that answered was started.
    // Until there is one since the last loss, the antenna offset may be missing or
    // old with nothing to tell so. A list entry that embeds its status counts
    // too: it would otherwise be polled for ever.
    private readonly Dictionary<string, int> _stateRead = new(StringComparer.Ordinal);
    // First list read that lacked a still-published radar.
    private readonly Dictionary<string, DateTime> _missingSince = new(StringComparer.Ordinal);

    /// <summary>The published radars, sorted by id.</summary>
    public IReadOnlyList<RadarInfo> Radars => _radars;

    /// <summary>A published radar was not in the last list; another read
    /// confirms before it is dropped.</summary>
    public bool HasMissing => _missingSince.Count > 0;

    public RadarInfo? Find(string id) => _radars.Find(r => r.Id == id);

    /// <summary>True once a <c>/state</c> read started since the stream was
    /// last lost has answered for the radar.</summary>
    public bool StateReadSinceLoss(string id) =>
        _stateRead.TryGetValue(id, out int losses) && losses == store.Losses;

    /// <summary>The stream names a radar that is not published, with a value
    /// newer than the list read started at
    /// <paramref name="listStart"/>.</summary>
    public bool StreamNamesUnlisted(DateTime? listStart) =>
        store.Entries.Any(kv => Find(kv.Key) is null && IsNewerThanList(kv.Value, listStart));

    /// <summary>Publishes the radars of a list whose read was started at
    /// <paramref name="fetchStart"/>, after <paramref name="losses"/> losses of
    /// the stream, sorted by id: servers return them in no fixed order, and
    /// reordering the rows under the helm's finger as they tap is bad UX. A
    /// duplicate id keeps its first entry.
    /// <para>A published radar the list lacks stays until a read started at
    /// least <see cref="RadarOverlayManager.PruneAfter"/> after the read that
    /// first missed it still lacks it: the grace is measured between reads, so
    /// a pass held up by a capability fetch doesn't shorten it.</para></summary>
    public void ApplyList(RadarList list, DateTime fetchStart, int losses, DateTime now)
    {
        var held = new Dictionary<string, RadarInfo>(StringComparer.Ordinal);
        foreach (var r in _radars) held.TryAdd(r.Id, r);

        var next = new List<RadarInfo>(list.Radars.Count);
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in list.Radars)
        {
            if (string.IsNullOrEmpty(r.Id) || !listed.Add(r.Id)) continue;
            _missingSince.Remove(r.Id);
            // A 3.4 list entry has its status from /state. One that embeds
            // it is not read there: its offset comes with the stream only.
            if (r.Status is not null) _stateRead[r.Id] = losses;
            held.TryGetValue(r.Id, out var previous);
            var merged = MergeLive(r, previous, new RestRead(r.Live, fetchStart), now);
            // An unchanged radar keeps its published entry, so a list read
            // that brought nothing new changes no view.
            next.Add(previous is not null && SameEntry(merged, previous) ? previous : merged);
        }
        foreach (var (id, previous) in held)
        {
            if (listed.Contains(id)) continue;
            if (!_missingSince.TryGetValue(id, out var since))
            {
                _missingSince[id] = fetchStart;
                next.Add(previous);
            }
            else if (fetchStart - since < RadarOverlayManager.PruneAfter) next.Add(previous);
            else _missingSince.Remove(id);
        }
        next.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        _radars = next;
    }

    /// <summary>A list read that failed keeps every radar, but not values
    /// that nothing has confirmed for too long.</summary>
    public void ApplyFailedList(DateTime fetchStart, DateTime now) =>
        _radars = _radars.ConvertAll(r => MergeLive(r, r, new RestRead(null, fetchStart), now));

    /// <summary>Merges the answers of <c>/state</c> reads (null = failed)
    /// started at <paramref name="fetchStart"/>, after
    /// <paramref name="losses"/> losses of the stream.</summary>
    public void ApplyStates(IEnumerable<(string Id, RadarLiveState? State)> states, DateTime fetchStart, int losses, DateTime now)
    {
        List<RadarInfo>? next = null;
        foreach (var (id, state) in states)
        {
            int index = _radars.FindIndex(r => r.Id == id);
            if (index < 0) continue;
            if (state is not null) _stateRead[id] = losses;
            Update(ref next, index, new RestRead(state, fetchStart), now);
        }
        if (next is not null) _radars = next;
    }

    /// <summary>Merges what the stream said since the last merge. True when it
    /// names a radar the list read started at <paramref name="listStart"/>
    /// could not know: one that powered up after it.</summary>
    public bool ApplyStream(DateTime? listStart, DateTime now)
    {
        bool namesNew = false;
        List<RadarInfo>? next = null;
        foreach (var (id, entry) in store.Entries)
        {
            if (_mergedEntries.TryGetValue(id, out var merged) && ReferenceEquals(merged, entry)) continue;
            int index = _radars.FindIndex(r => r.Id == id);
            if (index < 0) namesNew |= IsNewerThanList(entry, listStart);
            else Update(ref next, index, rest: null, now);
        }
        if (next is not null) _radars = next;
        return namesNew;
    }

    /// <summary>Forgets everything held for radars no longer published. Their
    /// stream values go too, as another radar may take the id later. Not when
    /// the stream has a value from after the list was read: then it is back.
    /// One that was never listed keeps its values, it may be soon.</summary>
    public void Prune(DateTime? listStart)
    {
        foreach (var id in _fieldTimes.Keys.Where(id => Find(id) is null).ToArray())
        {
            if (store.Entries.TryGetValue(id, out var entry) && !IsNewerThanList(entry, listStart)) store.Forget(id);
            _fieldTimes.Remove(id);
            _mergedEntries.Remove(id);
            _stateRead.Remove(id);
        }
    }

    /// <summary>Forgets every radar: another server has others, also where the
    /// ids are the same.</summary>
    public void Clear()
    {
        _radars = [];
        _fieldTimes.Clear();
        _mergedEntries.Clear();
        _missingSince.Clear();
        _stateRead.Clear();
    }

    // Copies the list at the first radar that changes, so a pass that brought
    // nothing new changes no view.
    private void Update(ref List<RadarInfo>? next, int index, RestRead? rest, DateTime now)
    {
        var current = _radars[index];
        var updated = MergeLive(current, current, rest, now);
        if (ReferenceEquals(updated, current)) return;
        next ??= new List<RadarInfo>(_radars);
        next[index] = updated;
    }

    // An entry with a value at or after the start of the list read: the
    // list could not have known about it.
    private static bool IsNewerThanList(RadarLiveEntry entry, DateTime? listStart) =>
        listStart is DateTime start && (entry.StatusUtc >= start || entry.RangeUtc >= start);

    /// <summary>The entry to publish for <paramref name="radar"/>: its
    /// live fields are, one by one, the newest of the value held
    /// so far, the REST read's (when this pass read REST) and the stream's.
    /// A REST read that left a field unknown keeps the held value only
    /// while it is trusted; a stream value takes part only while trusted.
    /// Trusted: the stream covers the radar, or the value is younger than
    /// <see cref="RadarOverlayManager.StreamLiveWindow"/>; the antenna offset always.</summary>
    private RadarInfo MergeLive(RadarInfo radar, RadarInfo? held, RestRead? rest, DateTime now)
    {
        string id = radar.Id;
        _fieldTimes.TryGetValue(id, out var times);
        bool covered = store.Covers(id);
        if (store.Entries.TryGetValue(id, out var live)) _mergedEntries[id] = live;

        var status = Newest<string>(
            Known(held?.Status, times.StatusAt), Known(rest?.State?.Status, rest?.At), restRead: rest is not null,
            Known(live?.Status, live?.StatusUtc), covered, now);
        var range = Newest<int>(
            Known(held?.Range, times.RangeAt), Known(rest?.State?.Range, rest?.At), restRead: rest is not null,
            Known(live?.Range, live?.RangeUtc), covered, now);
        // How the antenna is mounted does not go out of date: the offset is
        // always trusted, so a failed read cannot put the picture on the GPS.
        var forward = Newest<double>(
            Known(held?.AntennaForward, times.ForwardAt), Known(rest?.State?.AntennaForward, rest?.At), restRead: rest is not null,
            Known(live?.AntennaForward, live?.AntennaForwardUtc), covered: true, now);
        var starboard = Newest<double>(
            Known(held?.AntennaStarboard, times.StarboardAt), Known(rest?.State?.AntennaStarboard, rest?.At), restRead: rest is not null,
            Known(live?.AntennaStarboard, live?.AntennaStarboardUtc), covered: true, now);

        _fieldTimes[id] = new FieldTimes(status?.At, range?.At, forward?.At, starboard?.At);
        var merged = new RadarLiveState(status?.Value, range?.Value, forward?.Value, starboard?.Value);
        return merged == radar.Live ? radar : radar.WithLive(merged);
    }

    private static Timed<string>? Known(string? value, DateTime? at) =>
        value is not null && at is DateTime t ? new Timed<string>(value, t) : null;

    private static Timed<T>? Known<T>(T? value, DateTime? at) where T : struct =>
        value is T v && at is DateTime t ? new Timed<T>(v, t) : null;

    // A stream value stamped at the very instant a REST read started (or
    // a held value was known) counts as the newer: it reports a change,
    // REST reports a state.
    private static Timed<T>? Newest<T>(Timed<T>? held, Timed<T>? rest, bool restRead, Timed<T>? stream,
                                bool covered, DateTime now)
    {
        bool Trusted(Timed<T> v) => covered || now - v.At <= RadarOverlayManager.StreamLiveWindow;
        Timed<T>? best = rest;
        if (held is { } h && (!restRead || rest is not null || Trusted(h))
            && (best is not { } b || h.At > b.At))
            best = h;
        if (stream is { } s && Trusted(s) && (best is not { } c || s.At >= c.At))
            best = s;
        return best;
    }

    // Every field a component renders from an entry.
    private static bool SameEntry(RadarInfo a, RadarInfo b) =>
        a.Id == b.Id && a.Name == b.Name && a.Brand == b.Brand && a.Model == b.Model
        && a.SpokeDataUrl == b.SpokeDataUrl && a.Live == b.Live;

    /// <summary>When a published radar's live fields were known.</summary>
    private readonly record struct FieldTimes(DateTime? StatusAt, DateTime? RangeAt, DateTime? ForwardAt, DateTime? StarboardAt);

    /// <summary>A field value and the instant it was known.</summary>
    private readonly record struct Timed<T>(T Value, DateTime At);

    /// <summary>What one REST read said about a radar (null when it
    /// failed) and when the read started.</summary>
    private sealed record RestRead(RadarLiveState? State, DateTime At);
}
