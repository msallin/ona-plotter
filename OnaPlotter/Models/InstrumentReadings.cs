namespace OnaPlotter.Models;

/// <summary>What <see cref="InstrumentReadings.Record"/> made of a reading.</summary>
public enum ReadingKind
{
    /// <summary>A timestamp from the same <c>$source</c> no newer than the
    /// last one seen: the server's cache replayed on resubscribe, or a
    /// reading older than one already held. Ignored.</summary>
    Replay,
    /// <summary>The first reading from a source since the last subscribe:
    /// possibly the server's cached value of a sensor that died while
    /// Ona wasn't listening (a cold start, a reconnect). Held, never live
    /// until the source sends a newer one.</summary>
    Provisional,
    /// <summary>A live reading: it refreshes the channel.</summary>
    Live,
}

/// <summary>
/// The freshness state of every <see cref="InstrumentChannel"/>: its last
/// value, the monotonic <see cref="TimeProvider"/> timestamp of its last
/// live reading, and which channels are stale or lost.
/// <para>A channel is live once a reading is confirmed (a second update
/// from a source after a subscribe, or any reading without a Signal K
/// timestamp) and until its age reaches
/// <see cref="InstrumentFreshness.StaleAfter"/>, the server withdraws it
/// (null) or the device resumed from sleep (<see cref="Resume"/>). It is
/// lost once its age reaches <see cref="InstrumentFreshness.LostAfter"/>;
/// a channel held but never confirmed ages from its arrival.</para>
/// <para>The Signal K update <c>timestamp</c> is never a clock here (the
/// hello offset, an RTC-less Pi's drift and tablet clock steps are the
/// size of the thresholds); per channel and <c>$source</c> it only tells
/// a replay or an older reading from a new one.</para>
/// <para>The stale and lost sets are state, changed only by a reading, a
/// withdrawal, <see cref="Refresh"/> (driven every
/// <c>InstrumentFreshnessWatch.CheckInterval</c>) or
/// <see cref="Resume"/>, so a render never sees a value turn null between
/// its null check and its use. Fixed arrays and bit masks: nothing
/// allocates per reading.</para>
/// <para>Not synchronised: <see cref="NavigationData"/> calls every
/// mutator under its lock, and readers rely on Blazor WASM running on a
/// single thread, as the rest of <see cref="NavigationData"/> does.</para>
/// </summary>
public sealed class InstrumentReadings
{
    /// <summary>Sources remembered per channel. Two GPS receivers and a
    /// derived-data plugin is a busy installation; the slot with the
    /// oldest timestamp makes room for a fifth.</summary>
    internal const int SourcesPerChannel = 4;

    private readonly TimeProvider _time;
    private readonly double[] _values;
    private readonly long[] _readAt;
    private readonly long[] _staleAfter;
    private readonly long _lostAfter;
    private readonly string?[] _slotSource;
    private readonly long[] _slotTicks;
    private readonly bool[] _slotSeen;

    private int _held;
    private int _confirmed;
    private int _withdrawn;
    private int _suspended;
    private int _stale;
    private int _lost;
    private bool _subscribed;
    private long _lastRefreshWallTicks;
    private long _lastRefreshTimestamp;

    public InstrumentReadings(TimeProvider time)
    {
        _time = time;
        int count = InstrumentFreshness.ChannelCount;
        _values = new double[count];
        _readAt = new long[count];
        _staleAfter = new long[count];
        for (int i = 0; i < count; i++)
            _staleAfter[i] = ToTimestampSpan(InstrumentFreshness.StaleAfter((InstrumentChannel)i));
        _lostAfter = ToTimestampSpan(InstrumentFreshness.LostAfter);
        _slotSource = new string?[count * SourcesPerChannel];
        _slotTicks = new long[count * SourcesPerChannel];
        _slotSeen = new bool[count * SourcesPerChannel];
    }

    private long ToTimestampSpan(TimeSpan span) =>
        span.Ticks * _time.TimestampFrequency / TimeSpan.TicksPerSecond;

    /// <summary>Stale channels as of the last change (bits per
    /// <see cref="InstrumentFreshness.Bit"/>).</summary>
    public int StaleMask => _stale;

    /// <summary>Lost channels as of the last <see cref="Refresh"/>.</summary>
    public int LostMask => _lost;

    public bool IsHeld(InstrumentChannel c) => (_held & InstrumentFreshness.Bit(c)) != 0;

    public bool IsStale(InstrumentChannel c) => (_stale & InstrumentFreshness.Bit(c)) != 0;

    public bool IsWithdrawn(InstrumentChannel c) => (_withdrawn & InstrumentFreshness.Bit(c)) != 0;

    /// <summary>Live: confirmed and not stale.</summary>
    public bool IsLive(InstrumentChannel c) =>
        (_confirmed & ~_stale & InstrumentFreshness.Bit(c)) != 0;

    /// <summary>The live value, null when not live.</summary>
    public double? Live(InstrumentChannel c) => IsLive(c) ? _values[(int)c] : null;

    /// <summary>The last confirmed value while it is younger than
    /// <see cref="InstrumentFreshness.LostAfter"/> (read on the clock, not
    /// as of a refresh: alarm rules read it once per check).</summary>
    public double? LastKnown(InstrumentChannel c) =>
        (_confirmed & InstrumentFreshness.Bit(c)) != 0 && !IsLost(c) ? _values[(int)c] : null;

    /// <summary>Held and at least <see cref="InstrumentFreshness.LostAfter"/>
    /// old, on the clock.</summary>
    public bool IsLost(InstrumentChannel c) =>
        IsHeld(c) && _time.GetTimestamp() - _readAt[(int)c] >= _lostAfter;

    /// <summary>Stores the value of a reading that
    /// <see cref="Record"/> did not refuse.</summary>
    public void Set(InstrumentChannel c, double value) => _values[(int)c] = value;

    /// <summary>
    /// Classifies a reading of <paramref name="c"/> and updates the
    /// freshness state; the caller stores the value unless it is a
    /// <see cref="ReadingKind.Replay"/>.
    /// <code>
    /// no timestamp (0)                              -> Live
    /// n2k.115 12:00:01.250Z, then n2k.115 12:00:01.250Z -> Replay (resubscribe cache)
    /// n2k.115 12:00:01.250Z, then n2k.115 12:00:00.900Z -> Replay (older)
    /// first from a source since BeginSubscription   -> Provisional
    /// next newer one from that source              -> Live
    /// </code>
    /// </summary>
    /// <param name="sourceTicks">The update's <c>timestamp</c> ticks
    /// (server clock), 0 when it had none.</param>
    /// <param name="source">The update's <c>$source</c>; null and empty
    /// are one source.</param>
    public ReadingKind Record(InstrumentChannel c, long sourceTicks, string? source)
    {
        if (sourceTicks == 0)
        {
            MarkLive(c);
            return ReadingKind.Live;
        }
        source ??= "";
        int first = (int)c * SourcesPerChannel;
        int slot = -1, free = -1, oldest = first;
        for (int s = first; s < first + SourcesPerChannel; s++)
        {
            var known = _slotSource[s];
            if (known is null) { if (free < 0) free = s; continue; }
            if (string.Equals(known, source, StringComparison.Ordinal)) { slot = s; break; }
            if (_slotTicks[s] < _slotTicks[oldest]) oldest = s;
        }
        if (slot >= 0)
        {
            if (sourceTicks <= _slotTicks[slot]) return ReadingKind.Replay;
            _slotTicks[slot] = sourceTicks;
            if (_slotSeen[slot] || !_subscribed)
            {
                _slotSeen[slot] = true;
                MarkLive(c);
                return ReadingKind.Live;
            }
            _slotSeen[slot] = true;
            return MarkProvisional(c);
        }
        slot = free >= 0 ? free : oldest;
        _slotSource[slot] = source;
        _slotTicks[slot] = sourceTicks;
        _slotSeen[slot] = true;
        if (!_subscribed)
        {
            MarkLive(c);
            return ReadingKind.Live;
        }
        return MarkProvisional(c);
    }

    private void MarkLive(InstrumentChannel c)
    {
        int bit = InstrumentFreshness.Bit(c);
        _readAt[(int)c] = _time.GetTimestamp();
        _held |= bit;
        _confirmed |= bit;
        _withdrawn &= ~bit;
        _suspended &= ~bit;
        _stale &= ~bit;
        _lost &= ~bit;
    }

    /// <summary>A never-held channel ages from the provisional reading's
    /// arrival, so a dead sensor's cached value turns stale (and lost)
    /// on the usual schedule; a held one keeps its age.</summary>
    private ReadingKind MarkProvisional(InstrumentChannel c)
    {
        int bit = InstrumentFreshness.Bit(c);
        if ((_held & bit) == 0)
        {
            _held |= bit;
            _readAt[(int)c] = _time.GetTimestamp();
        }
        return ReadingKind.Provisional;
    }

    /// <summary>The server published null: stale at once, keeping its age.
    /// Returns true when the channel turned stale.</summary>
    public bool Withdraw(InstrumentChannel c)
    {
        int bit = InstrumentFreshness.Bit(c);
        if ((_held & bit) == 0) return false;
        _withdrawn |= bit;
        if ((_stale & bit) != 0) return false;
        _stale |= bit;
        return true;
    }

    /// <summary>Drops <paramref name="c"/> entirely (anchor raised): it reads
    /// as never received.</summary>
    public void Forget(InstrumentChannel c)
    {
        int bit = ~InstrumentFreshness.Bit(c);
        _held &= bit; _confirmed &= bit; _withdrawn &= bit;
        _suspended &= bit; _stale &= bit; _lost &= bit;
        int first = (int)c * SourcesPerChannel;
        Array.Clear(_slotSource, first, SourcesPerChannel);
        Array.Clear(_slotTicks, first, SourcesPerChannel);
        Array.Clear(_slotSeen, first, SourcesPerChannel);
    }

    /// <summary>A new subscription starts: the server replays its cache,
    /// so each source's next reading is provisional.</summary>
    public void BeginSubscription()
    {
        _subscribed = true;
        Array.Clear(_slotSeen);
    }

    /// <summary>
    /// Re-evaluates every channel against its thresholds: stale from the
    /// instant its age reaches <see cref="InstrumentFreshness.StaleAfter"/>
    /// (one tick younger is fresh), lost at
    /// <see cref="InstrumentFreshness.LostAfter"/>. Returns true when the
    /// stale or lost set changed.
    /// </summary>
    public bool Refresh()
    {
        long now = _time.GetTimestamp();
        _lastRefreshTimestamp = now;
        _lastRefreshWallTicks = _time.GetUtcNow().UtcTicks;
        int stale = (_withdrawn | _suspended) & _held, lost = 0;
        for (int i = 0; i < _readAt.Length; i++)
        {
            int bit = 1 << i;
            if ((_held & bit) == 0) continue;
            long age = now - _readAt[i];
            if (age >= _staleAfter[i]) stale |= bit;
            if (age >= _lostAfter) lost |= bit;
        }
        if (stale == _stale && lost == _lost) return false;
        _stale = stale;
        _lost = lost;
        return true;
    }

    /// <summary>
    /// The device resumed from sleep (iOS suspends the tab, and with it
    /// the monotonic clock). Every held channel reads stale until its
    /// next live reading, and each one is aged by the wall-clock time the
    /// monotonic clock missed, so a fix from before the sleep reads lost.
    /// <code>
    /// last refresh 12:00:00 (wall), resume 12:10:00, monotonic +1 s -> ages + 599 s
    /// </code>
    /// </summary>
    public void Resume()
    {
        if (_lastRefreshWallTicks != 0)
        {
            long wallGap = _time.GetUtcNow().UtcTicks - _lastRefreshWallTicks;
            long monoGap = (_time.GetTimestamp() - _lastRefreshTimestamp)
                * TimeSpan.TicksPerSecond / _time.TimestampFrequency;
            long missed = wallGap - monoGap;
            if (missed > 0)
            {
                long shift = missed * _time.TimestampFrequency / TimeSpan.TicksPerSecond;
                for (int i = 0; i < _readAt.Length; i++) _readAt[i] -= shift;
            }
        }
        _suspended = _held;
        Refresh();
    }
}
