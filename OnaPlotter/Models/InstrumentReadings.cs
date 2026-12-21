namespace OnaPlotter.Models;

/// <summary>What <see cref="InstrumentReadings.Record"/> made of a reading.</summary>
public enum ReadingKind
{
    /// <summary>From the same <c>$source</c>, the same timestamp and value
    /// as the last one seen (the server's cache replayed on resubscribe)
    /// or an older timestamp within the channel's
    /// <see cref="InstrumentFreshness.StaleAfter"/> (a delayed update).
    /// Ignored.</summary>
    Replay,
    /// <summary>The first reading from a source since the last subscribe,
    /// or after the server's clock stepped back: possibly the server's
    /// cached value of a sensor that died while Ona wasn't listening (a
    /// cold start, a reconnect). Held, never live until the source sends
    /// another one.</summary>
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
/// lost once its age reaches <see cref="InstrumentFreshness.LostAfter"/>,
/// unless a provisional reading arrived within
/// <see cref="ProvisionalGrace"/>; a channel held but never confirmed ages
/// from its arrival.</para>
/// <para>The Signal K update <c>timestamp</c> is never a clock here (the
/// hello offset, an RTC-less Pi's drift and tablet clock steps are the
/// size of the thresholds); per channel and <c>$source</c> it only tells
/// a replay or an older reading from a new one, and a jump back of more
/// than the channel's stale threshold is taken for a server clock step, not
/// a replay. A null withdraws a live value only when it
/// comes from that value's source.</para>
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

    /// <summary>How long a provisional reading holds off the lost verdict.
    /// After an iOS wake or a reconnect the server's cache replay arrives
    /// first and the live readings a second later; without this grace an
    /// aged channel would read lost (POSITION LOST, DEPTH LOST) for that
    /// second. Five 1 Hz updates is plenty for the live one to follow.</summary>
    public static readonly TimeSpan ProvisionalGrace = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time;
    private readonly double[] _values;
    private readonly long[] _readAt;
    private readonly long[] _staleAfter;
    private readonly long _lostAfter;
    private readonly string?[] _slotSource;
    private readonly long[] _slotTicks;
    private readonly double[] _slotValue;
    private readonly bool[] _slotSeen;
    private readonly long[] _provisionalAt;
    private readonly long _provisionalGrace;
    private readonly string?[] _liveSource;

    /// <summary>Per channel, in server-clock ticks: a timestamp more than
    /// its stale threshold older than the source's last one is no delayed
    /// update but the server clock stepping back (NTP on an RTC-less Pi, a
    /// manual set), and the source starts afresh. Any longer and a step
    /// back of, say, 25 s would freeze a 10 s instrument until the clock
    /// caught up.</summary>
    private readonly long[] _clockStepTicks;

    /// <summary>Channels lost when the last subscription began: a cache
    /// replay must not un-lose them (the lost alarm would clear and then
    /// fire again).</summary>
    private int _lostAtSubscribe;

    /// <summary>Channels <see cref="Resume"/> aged: their next provisional
    /// reading may start the grace once, although they read lost.</summary>
    private int _resumeAged;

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
        _slotValue = new double[count * SourcesPerChannel];
        _slotSeen = new bool[count * SourcesPerChannel];
        _provisionalGrace = ToTimestampSpan(ProvisionalGrace);
        // Far enough back that no grace is running, near enough not to
        // overflow a subtraction.
        _provisionalAt = new long[count];
        Array.Fill(_provisionalAt, long.MinValue / 4);
        _liveSource = new string?[count];
        _clockStepTicks = new long[count];
        for (int i = 0; i < count; i++)
            _clockStepTicks[i] = InstrumentFreshness.StaleAfter((InstrumentChannel)i).Ticks;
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

    /// <summary>Has a reading that counted as live at some point, as
    /// opposed to only a provisional one (a cached value nobody confirmed).</summary>
    public bool IsConfirmed(InstrumentChannel c) => (_confirmed & InstrumentFreshness.Bit(c)) != 0;

    /// <summary>Held and at least <see cref="InstrumentFreshness.LostAfter"/>
    /// old, on the clock, unless a provisional reading arrived within
    /// <see cref="ProvisionalGrace"/> (its live successor is on its way).</summary>
    public bool IsLost(InstrumentChannel c) => IsLostAt(c, _time.GetTimestamp());

    private bool IsLostAt(InstrumentChannel c, long now) =>
        IsHeld(c)
        && now - _readAt[(int)c] >= _lostAfter
        && now - _provisionalAt[(int)c] >= _provisionalGrace;

    /// <summary>Stores the value of a reading that
    /// <see cref="Record"/> did not refuse.</summary>
    public void Set(InstrumentChannel c, double value) => _values[(int)c] = value;

    /// <summary>
    /// Classifies a reading of <paramref name="c"/> and updates the
    /// freshness state; the caller stores the value unless it is a
    /// <see cref="ReadingKind.Replay"/>.
    /// <code>
    /// no timestamp (0)                                    -> Live
    /// n2k.115 12:00:01.250Z 4.2, then 12:00:01.250Z 4.2   -> Replay (same stamp, same value)
    /// n2k.115 12:00:01.250Z 4.2, then 12:00:01.250Z 4.3   -> Live (a publisher with a frozen stamp)
    /// n2k.115 12:00:01.250Z, then 12:00:00.900Z           -> Replay (older)
    /// n2k.115 12:00:01.250Z, then 11:00:01.250Z           -> Provisional (server clock stepped back)
    /// first from a source since BeginSubscription         -> Provisional
    /// next new one from that source                       -> Live
    /// </code>
    /// </summary>
    /// <param name="value">The reading, to tell a replay (same value) from
    /// a publisher that repeats its timestamp.</param>
    /// <param name="sourceTicks">The update's <c>timestamp</c> ticks
    /// (server clock), 0 when it had none.</param>
    /// <param name="source">The update's <c>$source</c>; null and empty
    /// are one source.</param>
    public ReadingKind Record(InstrumentChannel c, double value, long sourceTicks, string? source)
    {
        source ??= "";
        if (sourceTicks == 0)
        {
            MarkLive(c, source);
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
            long last = _slotTicks[slot];
            if (sourceTicks < last - _clockStepTicks[(int)c])
            {
                // The server clock stepped back: start the source afresh,
                // as after a subscribe.
                Seed(slot, sourceTicks, value);
                return MarkProvisional(c);
            }
            if (sourceTicks < last || (sourceTicks == last && _slotValue[slot].Equals(value)))
                return ReadingKind.Replay;
            _slotTicks[slot] = sourceTicks;
            _slotValue[slot] = value;
            if (_slotSeen[slot] || !_subscribed)
            {
                _slotSeen[slot] = true;
                MarkLive(c, source);
                return ReadingKind.Live;
            }
            _slotSeen[slot] = true;
            return MarkProvisional(c);
        }
        slot = free >= 0 ? free : oldest;
        _slotSource[slot] = source;
        Seed(slot, sourceTicks, value);
        if (!_subscribed)
        {
            MarkLive(c, source);
            return ReadingKind.Live;
        }
        return MarkProvisional(c);
    }

    private void Seed(int slot, long sourceTicks, double value)
    {
        _slotTicks[slot] = sourceTicks;
        _slotValue[slot] = value;
        _slotSeen[slot] = true;
    }

    private void MarkLive(InstrumentChannel c, string source)
    {
        int bit = InstrumentFreshness.Bit(c);
        _liveSource[(int)c] = source;
        _lostAtSubscribe &= ~bit;
        _resumeAged &= ~bit;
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
    /// <remarks>The grace (<see cref="ProvisionalGrace"/>) starts only for
    /// a channel that wasn't lost when the subscription began, or that
    /// <see cref="Resume"/> aged (once): a replay of a sensor already
    /// reported lost keeps it lost, so its alarm doesn't clear and fire
    /// again on every reconnect.</remarks>
    private ReadingKind MarkProvisional(InstrumentChannel c)
    {
        int bit = InstrumentFreshness.Bit(c);
        long now = _time.GetTimestamp();
        if ((_lostAtSubscribe & bit) == 0 || (_resumeAged & bit) != 0)
        {
            _provisionalAt[(int)c] = now;
            _resumeAged &= ~bit;
        }
        if ((_held & bit) == 0)
        {
            _held |= bit;
            _readAt[(int)c] = now;
        }
        return ReadingKind.Provisional;
    }

    /// <summary>
    /// The server published null: stale at once, keeping its age. A null
    /// from another source than the one the live value came from is
    /// ignored while that value is live: one of two publishers losing an
    /// input doesn't blank the other's reading. Returns true when the
    /// channel turned stale.
    /// </summary>
    public bool Withdraw(InstrumentChannel c, string? source)
    {
        int bit = InstrumentFreshness.Bit(c);
        if ((_held & bit) == 0) return false;
        if (IsLive(c) && !string.Equals(_liveSource[(int)c], source ?? "", StringComparison.Ordinal))
            return false;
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
        _lostAtSubscribe &= bit; _resumeAged &= bit;
        int first = (int)c * SourcesPerChannel;
        Array.Clear(_slotSource, first, SourcesPerChannel);
        Array.Clear(_slotTicks, first, SourcesPerChannel);
        Array.Clear(_slotValue, first, SourcesPerChannel);
        Array.Clear(_slotSeen, first, SourcesPerChannel);
        _provisionalAt[(int)c] = long.MinValue / 4;
        _liveSource[(int)c] = null;
    }

    /// <summary>A new subscription starts: the server replays its cache,
    /// so each source's next reading is provisional.</summary>
    /// <remarks>The slots' timestamps go too: a server whose clock stepped
    /// back while Ona was away would otherwise have every new reading
    /// taken for a replay of an older one.</remarks>
    public void BeginSubscription()
    {
        _subscribed = true;
        long now = _time.GetTimestamp();
        int lost = 0;
        for (int i = 0; i < _readAt.Length; i++)
            if (IsLostAt((InstrumentChannel)i, now)) lost |= 1 << i;
        _lostAtSubscribe = lost;
        Array.Clear(_slotSeen);
        Array.Clear(_slotTicks);
        Array.Clear(_slotValue);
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
            if (now - _readAt[i] >= _staleAfter[i]) stale |= bit;
            if (IsLostAt((InstrumentChannel)i, now)) lost |= bit;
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
        // Data from before the sleep needs a moment to be replaced: hold
        // off "lost" for the channels that weren't lost before it, as a
        // provisional reading would, so the wake itself raises no alarm.
        long now = _time.GetTimestamp();
        int aged = _held & ~_lost;
        for (int i = 0; i < _readAt.Length; i++)
            if ((aged & (1 << i)) != 0) _provisionalAt[i] = now;
        _resumeAged = aged;
        _suspended = _held;
        Refresh();
    }
}
