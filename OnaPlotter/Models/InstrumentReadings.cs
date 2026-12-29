using OnaPlotter.Utilities;

namespace OnaPlotter.Models;

/// <summary>What <see cref="InstrumentReadings.Record"/> made of a reading.</summary>
public enum ReadingKind
{
    /// <summary>From the same <c>$source</c>, the same timestamp and value
    /// as the last one seen (the server's cache replayed on resubscribe)
    /// or an older timestamp within the channel's
    /// <see cref="InstrumentFreshness.StaleAfter"/> (a delayed update); or a
    /// provisional reading that may not take the place of the held one
    /// (<see cref="InstrumentReadings.Record"/>).</summary>
    Ignored,
    /// <summary>The first reading from a source since the last subscribe,
    /// or after the server's clock stepped back: possibly the server's
    /// cached value of a sensor that died while Ona wasn't listening (a
    /// cold start, a reconnect). Or any reading that may have waited in the
    /// browser since before a sleep. Held, never live until the source
    /// sends another one.</summary>
    Provisional,
    /// <summary>A live reading: it refreshes the channel.</summary>
    Live,
}

/// <summary>
/// The freshness state of every <see cref="InstrumentChannel"/>: its last
/// value, the monotonic <see cref="TimeProvider"/> timestamp of its last
/// live reading, and which channels are stale or lost.
/// <para>A channel is live once a reading is confirmed (a second update
/// from a source after a subscribe or a backlog, or any reading without a
/// Signal K timestamp; none during a <see cref="Backlog"/>) and
/// until its age reaches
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
/// its null check and its use. Arrays and bit masks: nothing allocates per
/// reading, only a channel's fifth, ninth, ... source does, once.</para>
/// <para>A channel whose sources may legitimately send only changes (an
/// autopilot's state and targets) is recorded with <see cref="Report"/>
/// instead: it goes stale like any other, and
/// <see cref="IsLastReported"/> then tells a source that kept repeating
/// itself and stopped (dead) from one that only ever sent changes (its
/// silence says nothing).</para>
/// <para>Not synchronised: <see cref="NavigationData"/> calls every
/// mutator under its lock, and readers rely on Blazor WASM running on a
/// single thread, as the rest of <see cref="NavigationData"/> does.</para>
/// </summary>
public sealed class InstrumentReadings
{
    /// <summary>Sources a channel has room for at first. Two GPS receivers
    /// and a derived-data plugin is a busy installation; a channel with
    /// more grows. One that forgot a source to make room for the next
    /// would take every reading for a source's first, and never confirm
    /// any of them.</summary>
    internal const int InitialSources = 4;

    /// <summary>A source silent this long gives its place to a new one, so
    /// a server that names its sources anew on every restart doesn't grow
    /// a channel for as long as the page is open.</summary>
    internal static readonly TimeSpan SourceForgottenAfter = TimeSpan.FromMinutes(10);

    /// <summary>What is remembered of one <c>$source</c> of a channel.</summary>
    private struct SourceSlot
    {
        public string? Source;
        /// <summary>Server-clock ticks of its last reading, 0 after a
        /// subscribe.</summary>
        public long Ticks;
        /// <summary>Monotonic ticks of its last reading when that one had no
        /// timestamp, 0 otherwise.</summary>
        public long ArrivedAt;
        public double Value;
        /// <summary>Its next new reading is live.</summary>
        public bool Seen;
        /// <summary>Monotonic timestamp of its last message.</summary>
        public long HeardAt;
        /// <summary>When its unbroken run began, on the clock of its
        /// readings (<see cref="Ticks"/> or <see cref="ArrivedAt"/>): no two
        /// readings further apart than the stale threshold.</summary>
        public long RunSince;
        /// <summary>Readings in the run that said the same as the one
        /// before.</summary>
        public int Repeats;
        /// <summary>It sends its value again and again, changed or not:
        /// its silence means it is gone.</summary>
        public bool Repeater;
    }

    /// <summary>Unchanged readings that, over a run as long as the stale
    /// threshold, show that a source repeats itself. A source that sends
    /// changes only may say the same thing twice (a helm pressing Auto
    /// again), but not at that rate for that long.</summary>
    private const int RepeatsOfARepeater = 3;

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
    private readonly SourceSlot[][] _slots;
    private readonly long _sourceForgottenAfter;
    private readonly long[] _provisionalAt;
    private readonly long _provisionalGrace;

    // The held value's source, null without a value, and the server-clock
    // ticks of that reading.
    private readonly string?[] _heldSource;
    private readonly long[] _heldTicks;

    // Report channels only: whether the held value's source still stands by
    // it (no null since), and whether it repeats itself.
    private int _reported;
    private int _reportRepeats;

    /// <summary>The stale thresholds in server-clock ticks. A timestamp
    /// more than that older than the source's last one is no delayed
    /// update but the server clock stepping back (NTP on an RTC-less Pi, a
    /// manual set), and the source starts afresh. Any longer and a step
    /// back of, say, 25 s would freeze a 15 s instrument until the clock
    /// caught up.</summary>
    private readonly long[] _staleTicks;

    /// <summary>Channels lost when the last subscription began: a cache
    /// replay must not un-lose them (the lost alarm would clear and then
    /// fire again).</summary>
    private int _lostAtSubscribe;

    /// <summary>Channels <see cref="Resume"/> aged: their next provisional
    /// reading may start the grace once, although they read lost.</summary>
    private int _resumeAged;

    /// <summary>Channels <see cref="Resume"/> found held that had no reading
    /// since.</summary>
    private int _silentSinceResume;

    private int _held;
    private int _confirmed;
    private int _withdrawn;
    private int _suspended;
    private int _stale;
    private int _lost;
    // A source's first reading may come from the server's cache.
    private bool _subscribed;
    private bool _backlog;
    private ClockMoment? _lastRefresh;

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
        _slots = new SourceSlot[count][];
        for (int i = 0; i < count; i++) _slots[i] = new SourceSlot[InitialSources];
        _sourceForgottenAfter = ToTimestampSpan(SourceForgottenAfter);
        _provisionalGrace = ToTimestampSpan(ProvisionalGrace);
        // Far enough back that no grace is running, near enough not to
        // overflow a subtraction.
        _provisionalAt = new long[count];
        Array.Fill(_provisionalAt, long.MinValue / 4);
        _heldSource = new string?[count];
        _heldTicks = new long[count];
        _staleTicks = new long[count];
        for (int i = 0; i < count; i++)
            _staleTicks[i] = InstrumentFreshness.StaleAfter((InstrumentChannel)i).Ticks;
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

    /// <summary>
    /// Classifies a reading of <paramref name="c"/>, updates the freshness
    /// state and holds the value unless it is <see cref="ReadingKind.Ignored"/>.
    /// A provisional one never takes the place of a live value, and that of
    /// another source only when it is newer: the alarms ride through a gap on
    /// the last value (<see cref="LastKnown"/>), and what the server kept of a
    /// dead sensor must not become it.
    /// <code>
    /// any new one during a Backlog                        -> Provisional
    /// no timestamp (0)                                    -> Live
    /// n2k.115 12:00:01.250Z 4.2, then 12:00:01.250Z 4.2   -> Ignored (same stamp, same value)
    /// n2k.115 12:00:01.250Z 4.2, then 12:00:01.250Z 4.3   -> Live (a publisher with a frozen stamp)
    /// n2k.115 12:00:01.250Z, then 12:00:00.900Z           -> Ignored (older)
    /// n2k.115 12:00:01.250Z, then 11:00:01.250Z           -> Provisional (server clock stepped back)
    /// first from a source since BeginSubscription,
    /// or since a backlog ended                            -> Provisional
    /// next new one from that source                       -> Live
    /// provisional, no newer than the held one of another  -> Ignored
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
        bool wasLive = IsLive(c);
        var kind = sourceTicks == 0 ? Confirm(c) : RecordStamped(c, value, sourceTicks, source, out _);
        if (kind == ReadingKind.Ignored) return kind;
        if (kind == ReadingKind.Provisional
            && (wasLive || (IsHeldOfAnother(c, source) && sourceTicks <= _heldTicks[(int)c])))
            return ReadingKind.Ignored;
        Hold(c, value, sourceTicks, source);
        return kind;
    }

    private bool IsHeldOfAnother(InstrumentChannel c, string source) =>
        _heldSource[(int)c] is { } held && !string.Equals(held, source, StringComparison.Ordinal);

    private void Hold(InstrumentChannel c, double value, long sourceTicks, string source)
    {
        int i = (int)c;
        _values[i] = value;
        _heldSource[i] = source;
        _heldTicks[i] = sourceTicks;
    }

    /// <param name="repeater"><see cref="SourceSlot.Repeater"/> of the
    /// source.</param>
    private ReadingKind RecordStamped(InstrumentChannel c, double value, long sourceTicks, string source, out bool repeater)
    {
        ref var slot = ref SlotOf(c, source, out bool known);
        if (!known)
        {
            slot.Source = source;
            Seed(ref slot, sourceTicks, value);
            repeater = false;
            return _subscribed ? MarkProvisional(c) : Confirm(c);
        }
        long last = slot.Ticks;
        long stale = _staleTicks[(int)c];
        if (sourceTicks < last - stale)
        {
            // The server clock stepped back: start the source afresh, as
            // after a subscribe.
            Seed(ref slot, sourceTicks, value);
            repeater = slot.Repeater;
            return MarkProvisional(c);
        }
        if (sourceTicks < last || (sourceTicks == last && slot.Value.Equals(value)))
        {
            repeater = slot.Repeater;
            return ReadingKind.Ignored;
        }
        LearnRepeats(ref slot, slot.ArrivedAt == 0 ? last : 0, sourceTicks, value, stale);
        repeater = slot.Repeater;
        slot.Ticks = sourceTicks;
        slot.ArrivedAt = 0;
        slot.Value = value;
        bool confirmed = slot.Seen || !_subscribed;
        slot.Seen = true;
        return confirmed ? Confirm(c) : MarkProvisional(c);
    }

    /// <summary>Learns from a reading without a timestamp, by its arrival,
    /// whether its source repeats itself
    /// (<see cref="SourceSlot.Repeater"/>).</summary>
    private bool LearnByArrival(InstrumentChannel c, double value, string source)
    {
        ref var slot = ref SlotOf(c, source, out _);
        slot.Source = source;
        long arrived = _time.GetElapsedTime(0, slot.HeardAt).Ticks;
        LearnRepeats(ref slot, slot.ArrivedAt, arrived, value, _staleTicks[(int)c]);
        slot.ArrivedAt = arrived;
        slot.Value = value;
        return slot.Repeater;
    }

    /// <summary>The slot of <paramref name="source"/>, or
    /// (<paramref name="known"/> false) an empty one for it: a free one,
    /// that of a source silent for <see cref="SourceForgottenAfter"/>, or
    /// a new one.</summary>
    private ref SourceSlot SlotOf(InstrumentChannel c, string source, out bool known)
    {
        ref var slots = ref _slots[(int)c];
        long now = _time.GetTimestamp();
        int room = -1;
        for (int i = 0; i < slots.Length; i++)
        {
            if (slots[i].Source is not { } name)
            {
                // Slots fill in order: past a free one there is none.
                if (room < 0) room = i;
                break;
            }
            if (string.Equals(name, source, StringComparison.Ordinal))
            {
                slots[i].HeardAt = now;
                known = true;
                return ref slots[i];
            }
            if (room < 0 && now - slots[i].HeardAt >= _sourceForgottenAfter) room = i;
        }
        if (room < 0)
        {
            room = slots.Length;
            Array.Resize(ref slots, room * 2);
        }
        slots[room] = new SourceSlot { HeardAt = now };
        known = false;
        return ref slots[room];
    }

    /// <summary>
    /// Learns from a source's new reading whether it repeats itself
    /// (<see cref="SourceSlot.Repeater"/>).
    /// <code>
    /// auto, auto, auto, ... every second for 15 s   -> repeats itself
    /// auto, 20 minutes, standby, 3 minutes, auto    -> doesn't
    /// </code>
    /// A repeater that was silent and comes back with another value starts
    /// over: the change may be what made it speak.
    /// </summary>
    /// <param name="last">When its last reading was, on the clock of
    /// <paramref name="ticks"/>; 0 when that is unknown (the first since a
    /// subscribe).</param>
    private static void LearnRepeats(ref SourceSlot slot, long last, long ticks, double value, long stale)
    {
        bool same = slot.Value.Equals(value);
        if (last == 0 || ticks - last > stale)
        {
            if (last != 0 && !same) slot.Repeater = false;
            slot.RunSince = ticks;
            slot.Repeats = 0;
            return;
        }
        if (slot.Repeater || !same) return;
        slot.Repeats++;
        slot.Repeater = slot.Repeats >= RepeatsOfARepeater && ticks - slot.RunSince >= stale;
    }

    /// <summary>
    /// <see cref="Record"/> for a channel whose sources may send changes
    /// only. True when it was taken as the channel's: a live reading, or a
    /// provisional one that is the word of the source the held value came from
    /// (a pilot switched off while Ona was not listening says so once, in the
    /// server's cache), or that is newer than a held value which is not live.
    /// </summary>
    public bool Report(InstrumentChannel c, double value, long sourceTicks, string? source)
    {
        int bit = InstrumentFreshness.Bit(c);
        source ??= "";
        bool wasLive = IsLive(c);
        bool repeater;
        ReadingKind kind;
        if (sourceTicks == 0)
        {
            kind = Confirm(c);
            repeater = LearnByArrival(c, value, source);
        }
        else
        {
            kind = RecordStamped(c, value, sourceTicks, source, out repeater);
        }
        if (kind == ReadingKind.Ignored) return false;
        if (kind == ReadingKind.Provisional && (_reported & bit) != 0
            && IsHeldOfAnother(c, source)
            && (wasLive || sourceTicks <= _heldTicks[(int)c]))
            return false;
        Hold(c, value, sourceTicks, source);
        _reported |= bit;
        if (repeater) _reportRepeats |= bit;
        else _reportRepeats &= ~bit;
        return true;
    }

    /// <summary>
    /// Whether the value of a <see cref="Report"/> channel that is not live
    /// may still hold: its source never kept repeating itself and has not
    /// withdrawn it, so nobody can tell a healthy silence from a dead one.
    /// To be shown as last reported, never as current.
    /// </summary>
    public bool IsLastReported(InstrumentChannel c) =>
        (_reported & ~_reportRepeats & InstrumentFreshness.Bit(c)) != 0 && !IsLive(c);

    /// <summary>The live value, or the one <see cref="IsLastReported"/>.</summary>
    public double? Reported(InstrumentChannel c) =>
        IsLive(c) || IsLastReported(c) ? _values[(int)c] : null;

    private ReadingKind Confirm(InstrumentChannel c)
    {
        if (_backlog) return MarkProvisional(c);
        MarkLive(c);
        return ReadingKind.Live;
    }

    private static void Seed(ref SourceSlot slot, long sourceTicks, double value)
    {
        slot.Ticks = sourceTicks;
        slot.ArrivedAt = 0;
        slot.Value = value;
        slot.Seen = true;
        slot.RunSince = sourceTicks;
        slot.Repeats = 0;
    }

    private void MarkLive(InstrumentChannel c)
    {
        int bit = InstrumentFreshness.Bit(c);
        _lostAtSubscribe &= ~bit;
        _resumeAged &= ~bit;
        _silentSinceResume &= ~bit;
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
    /// <see cref="Resume"/> aged (once, not counting a backlog, whose link
    /// may yet prove dead): a replay of a sensor already
    /// reported lost keeps it lost, so its alarm doesn't clear and fire
    /// again on every reconnect.</remarks>
    private ReadingKind MarkProvisional(InstrumentChannel c)
    {
        int bit = InstrumentFreshness.Bit(c);
        long now = _time.GetTimestamp();
        if ((_lostAtSubscribe & bit) == 0 || (_resumeAged & bit) != 0)
        {
            _provisionalAt[(int)c] = now;
            if (!_backlog) _resumeAged &= ~bit;
        }
        _silentSinceResume &= ~bit;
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
    /// channel turned stale, or its <see cref="IsLastReported"/> value
    /// went: only the null of the source that value came from takes it.
    /// </summary>
    public bool Withdraw(InstrumentChannel c, string? source)
    {
        int bit = InstrumentFreshness.Bit(c);
        source ??= "";
        if ((_held & bit) == 0) return false;
        bool isAnothers = IsHeldOfAnother(c, source);
        if (IsLive(c) && isAnothers) return false;
        bool wasLastReported = IsLastReported(c);
        if (!isAnothers) _reported &= ~bit;
        _withdrawn |= bit;
        if ((_stale & bit) != 0) return wasLastReported && !IsLastReported(c);
        _stale |= bit;
        return true;
    }

    /// <summary>Drops <paramref name="c"/> entirely (anchor raised): it reads
    /// as never received.</summary>
    public void Forget(InstrumentChannel c)
    {
        int keep = ~InstrumentFreshness.Bit(c);
        _held &= keep; _confirmed &= keep; _withdrawn &= keep;
        _suspended &= keep; _stale &= keep; _lost &= keep;
        _lostAtSubscribe &= keep; _resumeAged &= keep; _silentSinceResume &= keep;
        _reported &= keep; _reportRepeats &= keep;
        Array.Clear(_slots[(int)c]);
        _provisionalAt[(int)c] = long.MinValue / 4;
        _heldSource[(int)c] = null;
    }

    /// <summary>The held values may be another vessel's: any reading of the
    /// next one is newer than they are.</summary>
    public void ChangeVessel() => Array.Clear(_heldTicks);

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
        foreach (var slots in _slots)
            foreach (ref var slot in slots.AsSpan())
            {
                slot.Seen = false;
                slot.Ticks = 0;
                slot.ArrivedAt = 0;
                slot.Value = 0;
            }
    }

    /// <summary>Whether readings may have waited in the browser since
    /// before a sleep: until that is over none counts as live.</summary>
    /// <remarks>Nor does each source's next one then: a server that could
    /// not send during the sleep sends the last value it kept of every
    /// source only after the backlog, and the sensor may be dead by
    /// now.</remarks>
    public bool Backlog => _backlog;

    /// <summary><see cref="Backlog"/> starts.</summary>
    public void BeginBacklog() => _backlog = true;

    /// <summary><see cref="Backlog"/> is over, if there was one.</summary>
    /// <param name="linkLives">The server answered. Otherwise the link is
    /// gone, and the replay on the next one still gets its grace.</param>
    public void EndBacklog(bool linkLives)
    {
        if (!_backlog) return;
        _backlog = false;
        _subscribed = true;
        foreach (var slots in _slots)
            foreach (ref var slot in slots.AsSpan()) slot.Seen = false;
        if (linkLives) _resumeAged = 0;
    }

    /// <summary>
    /// Re-evaluates every channel against its thresholds: stale from the
    /// instant its age reaches <see cref="InstrumentFreshness.StaleAfter"/>
    /// (one tick younger is fresh), lost at
    /// <see cref="InstrumentFreshness.LostAfter"/>. Returns true when the
    /// stale or lost set changed.
    /// </summary>
    /// <param name="at">The time it is.</param>
    public bool Refresh(ClockMoment at)
    {
        _lastRefresh = at;
        long now = at.Timestamp;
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
        var resumed = ClockMoment.Now(_time);
        if (_lastRefresh is { } last)
        {
            long shift = (long)(resumed.MissedSince(last, _time).TotalSeconds * _time.TimestampFrequency);
            for (int i = 0; i < _readAt.Length; i++) _readAt[i] -= shift;
        }
        // Data from before the sleep needs a moment to be replaced: hold
        // off "lost" for the channels that weren't lost before it, as a
        // provisional reading would, so the wake itself raises no alarm.
        // Not again for one that stayed silent since the last resume: in a
        // hidden tab each check, a minute after the last, is a resume, and
        // a dead sensor would never be reported. The price: when the device
        // sleeps again before a channel was heard, that channel may show as
        // lost until its first reading.
        long now = resumed.Timestamp;
        int aged = _held & ~_lost & ~_silentSinceResume;
        for (int i = 0; i < _readAt.Length; i++)
            if ((aged & (1 << i)) != 0) _provisionalAt[i] = now;
        _resumeAged = aged;
        _suspended = _silentSinceResume = _held;
        Refresh(resumed);
    }
}
