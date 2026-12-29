using System.Runtime.InteropServices;

namespace OnaPlotter.Utilities;

/// <summary>A sample that carries its own timestamp.</summary>
internal interface ITimedSample
{
    DateTime Ts { get; }
}

/// <summary>
/// Time-ordered sample store behind <see cref="RollingScalarSeries"/>,
/// <see cref="RollingDirectionSeries"/> and
/// <see cref="ApparentWindBuffer"/>: samples are retained for up to
/// <see cref="MaxRetention"/> and queries walk a caller-chosen sub-window.
///
/// <para>Storage: <see cref="List{T}"/> + a logical <see cref="Head"/>
/// index. Eviction advances the head (O(1) per drop) and physically
/// compacts only when the dead prefix reaches half the list (amortised
/// O(1) per evict). Indexed access lets queries walk newest -&gt; oldest
/// and break as soon as a sample falls outside the window: a 30 s mean on
/// a 180-min retention buffer touches ~30 entries, not 10,800.</para>
///
/// <para>Live indices run <see cref="Head"/> to <see cref="End"/>
/// (exclusive); timestamps are monotonic ascending across them.</para>
/// </summary>
internal sealed class TimeWindowBuffer<T> where T : struct, ITimedSample
{
    private readonly TimeProvider _time;
    private List<T> _samples = [];

    public TimeWindowBuffer(TimeSpan maxRetention, TimeProvider time)
    {
        if (maxRetention <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxRetention), "must be positive");
        MaxRetention = maxRetention;
        _time = time;
    }

    /// <summary>Longest sub-window any consumer is expected to ask
    /// about. Older samples are evicted automatically; queries with a
    /// window past this find nothing.</summary>
    public TimeSpan MaxRetention { get; }

    /// <summary>Increments whenever the retained sample set changes
    /// (append, seed, eviction). Lets renderers cache a projection of
    /// the buffer and skip rebuilding it while nothing changed.</summary>
    public long Version { get; private set; }

    public DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>First live index. Items before it are evicted but not yet
    /// shifted out of the list.</summary>
    public int Head { get; private set; }

    /// <summary>How many samples have expired. It gives each live one a
    /// lasting number, Evicted + index - Head, for as long as the
    /// <see cref="Edition"/> stays.</summary>
    public long Evicted { get; private set; }

    /// <summary>Rises when samples go in between others or are taken back:
    /// a seed, a clock set back.</summary>
    public int Edition { get; private set; }

    /// <summary>One past the last live index.</summary>
    public int End => _samples.Count;

    public T this[int index] => _samples[index];

    /// <summary>Number of live samples, after evicting expired ones.</summary>
    public int Count
    {
        get
        {
            EvictOlderThan(Now - MaxRetention);
            return _samples.Count - Head;
        }
    }

    /// <summary>Append a sample stamped now. Any that are later, from before
    /// the clock was set back, go: they would break the order and pass for
    /// the newest.</summary>
    public void Add(T sample)
    {
        int end = _samples.Count;
        while (end > Head && _samples[end - 1].Ts > sample.Ts) end--;
        if (end < _samples.Count)
        {
            _samples.RemoveRange(end, _samples.Count - end);
            Edition++;
        }

        _samples.Add(sample);
        Version++;
        EvictOlderThan(sample.Ts - MaxRetention);
    }

    /// <summary>
    /// Fills the holes among the samples held with recorded ones, e.g. from a
    /// SignalK history fetch: the time before the app started and any it
    /// slept through. A recorded sample is taken when no sample held before
    /// the call is closer to it than <paramref name="minGap"/>, so with the
    /// live sampling period as the gap a stretch sampled live takes none, and
    /// a repeated call adds nothing.
    /// <para>Example, a gap of 5 s: held 10:00:00 and 10:00:20, recorded every
    /// 5 s from 10:00:02: 10:00:07 and 10:00:12 go in, :02 and :17 are too
    /// close.</para>
    /// <para>Recorded samples are not compared with each other but for their
    /// order: one that is not later than the one before it is dropped, as are
    /// those in the future or older than <see cref="MaxRetention"/>.</para>
    /// </summary>
    public void Seed(IEnumerable<T> recorded, TimeSpan minGap)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(minGap, TimeSpan.Zero);
        var now = Now;
        var cutoff = now - MaxRetention;
        EvictOlderThan(cutoff);

        var merged = new List<T>(_samples.Count - Head);
        int next = Head;
        int added = 0;
        var last = DateTime.MinValue;
        foreach (var sample in recorded)
        {
            var ts = sample.Ts;
            if (ts > now || ts < cutoff || ts <= last) continue;
            last = ts;
            while (next < _samples.Count && _samples[next].Ts <= ts) merged.Add(_samples[next++]);
            if (next > Head && ts - _samples[next - 1].Ts < minGap) continue;
            if (next < _samples.Count && _samples[next].Ts - ts < minGap) continue;
            merged.Add(sample);
            added++;
        }
        if (added == 0) return;

        merged.AddRange(CollectionsMarshal.AsSpan(_samples)[next..]);
        _samples = merged;
        Head = 0;
        Version++;
        Edition++;
    }

    /// <summary>Lowest live index at or after <paramref name="cutoff"/>,
    /// or <see cref="End"/> when none is.</summary>
    public int FirstIndexSince(DateTime cutoff)
    {
        var samples = CollectionsMarshal.AsSpan(_samples);
        int low = Head, high = samples.Length;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (samples[middle].Ts < cutoff) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    /// <summary>Validates the query, evicts, and gates on warmup: the
    /// buffer must span at least <paramref name="warmupRatio"/> of the
    /// window, so a noisy value does not publish on first connect off one
    /// or two samples. False means the caller reports "no value";
    /// otherwise <paramref name="cutoff"/> is the start of the window.</summary>
    public bool TryPrepareQuery(TimeSpan window, double warmupRatio, out DateTime cutoff)
    {
        cutoff = default;
        if (window <= TimeSpan.Zero || window > MaxRetention) return false;
        if (warmupRatio < 0 || warmupRatio > 1) return false;
        var now = Now;
        EvictOlderThan(now - MaxRetention);
        if (_samples.Count - Head == 0) return false;
        var coverage = now - _samples[Head].Ts;
        if (coverage < window * warmupRatio) return false;
        cutoff = now - window;
        return true;
    }

    /// <summary>Drops samples older than <paramref name="cutoff"/> (and
    /// publishes a new <see cref="Version"/>); queries call it with
    /// <c>now - MaxRetention</c> before reading.</summary>
    public void EvictOlderThan(DateTime cutoff)
    {
        // Advance head past dead samples - O(k) per call where k is the
        // number falling off the front (usually 0 or 1).
        int before = Head;
        while (Head < _samples.Count && _samples[Head].Ts < cutoff)
            Head++;
        if (Head != before)
        {
            Version++;
            Evicted += Head - before;
        }
        // Compact when the dead prefix reaches half the list size,
        // amortising the O(N) shift to O(1) per eviction.
        if (Head > 0 && Head >= _samples.Count / 2)
            Compact();
    }

    private void Compact()
    {
        if (Head == 0) return;
        _samples.RemoveRange(0, Head);
        Head = 0;
    }
}
