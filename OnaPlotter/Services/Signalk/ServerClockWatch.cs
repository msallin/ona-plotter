using System.Runtime.InteropServices;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// Notices that the last hello no longer tells how far the server's clock
/// and this device's are apart: one was set while the connection was up (an
/// RTC-less Pi whose NTP or GPS time arrives late), or the hello itself was
/// late. By the old figure everything new reads wrong: older than what is
/// held, so AIS targets stand still, or from the future, which counts as
/// now.
/// <para>Judged per source of the own boat's data, as one with a clock of its
/// own (a GPS) goes on as before. The hello is asked for anew once a source
/// wasn't on time for <see cref="ConfirmedAfter"/> and either
/// <list type="bullet">
/// <item>it was before, and its age jumped by more than the time that passed,
/// or its data comes from the future:
/// <code>
/// 12:00:01 0.2 s old
/// 12:00:02 600 s old, or 600 s ahead -> jumped
/// 12:00:07 still not on time         -> tell
/// </code></item>
/// <item>or no source was on time meanwhile, so nothing speaks for the
/// hello.</item>
/// </list></para>
/// <para>It may still be the sources: a log played back, a receiver whose own
/// clock was set. The next hello then tells the same as the last, and they
/// aren't believed again until one tells otherwise or they were on time for
/// <see cref="BelievedAgainAfter"/>.</para>
/// <para>A step within <see cref="OnTimeWithin"/> goes unnoticed, and so
/// does any while no source carries timestamps from the server's clock.</para>
/// </summary>
internal sealed class ServerClockWatch
{
    /// <summary>Data this far from now is on time: more than a network and
    /// a slow instrument take.</summary>
    internal static readonly TimeSpan OnTimeWithin = TimeSpan.FromSeconds(10);

    /// <summary>Several updates of a 1 Hz instrument.</summary>
    internal static readonly TimeSpan ConfirmedAfter = TimeSpan.FromSeconds(5);

    /// <summary>A receiver whose clock comes and goes costs a reconnect no
    /// more often than this.</summary>
    internal static readonly TimeSpan BelievedAgainAfter = TimeSpan.FromMinutes(10);

    private struct SourceClock
    {
        public bool OnTime;

        /// <summary>It went off time in a way that a slow link doesn't
        /// explain.</summary>
        public bool Jumped;

        /// <summary>It was wrong, or the last hello is still to tell.</summary>
        public bool Disbelieved;

        /// <summary>Monotonic timestamp since when it is on time, or isn't.</summary>
        public long Since;

        /// <summary>Of its last data on time, null before the first.</summary>
        public long? LastOnTime;
    }

    private readonly TimeProvider _time;
    private readonly Action _onHelloWrong;
    private readonly Dictionary<string, SourceClock> _sources = new(StringComparer.Ordinal);
    private TimeSpan? _offset;

    /// <summary>A hello was asked for because no source was on time. One is
    /// enough for all that play a log, also those heard of later.</summary>
    private bool _askedForAll;

    /// <param name="time">The clock.</param>
    /// <param name="onHelloWrong">The server's time is needed anew.</param>
    public ServerClockWatch(TimeProvider time, Action onHelloWrong)
    {
        _time = time;
        _onHelloWrong = onHelloWrong;
    }

    /// <summary>The server told its time, <paramref name="offset"/> behind
    /// this device's.</summary>
    public void Measured(TimeSpan offset)
    {
        bool same = _offset is { } before && (offset - before).Duration() < OnTimeWithin;
        _offset = offset;
        if (same)
        {
            ForgetAllButDisbelieved();
            return;
        }
        _sources.Clear();
        _askedForAll = false;
    }

    /// <summary>An update of the own boat came from <paramref name="source"/>,
    /// <paramref name="age"/> old by the server time last told.</summary>
    public void Saw(string? source, TimeSpan age)
    {
        // No hello to doubt.
        if (_offset is null) return;
        ref var clock = ref CollectionsMarshal.GetValueRefOrAddDefault(_sources, source ?? "", out bool known);
        long now = _time.GetTimestamp();
        bool onTime = age.Duration() < OnTimeWithin;
        if (!known || clock.OnTime != onTime)
        {
            clock.Jumped = !onTime && clock.LastOnTime is { } last
                && (age < TimeSpan.Zero || age > _time.GetElapsedTime(last, now) + OnTimeWithin);
            clock.OnTime = onTime;
            clock.Since = now;
        }
        var lasts = _time.GetElapsedTime(clock.Since, now);
        if (onTime)
        {
            clock.LastOnTime = now;
            if (clock.Disbelieved && lasts >= BelievedAgainAfter)
            {
                clock.Disbelieved = false;
                _askedForAll = false;
            }
            return;
        }
        if (clock.Disbelieved || lasts < ConfirmedAfter) return;
        if (!clock.Jumped)
        {
            if (_askedForAll) return;
            if (AnyOnTimeSince(clock.Since))
            {
                clock.Since = now;
                return;
            }
            _askedForAll = true;
        }
        DisbelieveAllOffTime();
        _onHelloWrong();
    }

    private bool AnyOnTimeSince(long timestamp)
    {
        foreach (var (_, clock) in _sources)
            if (clock.LastOnTime >= timestamp) return true;
        return false;
    }

    /// <summary>They all wait for the same hello. Those last on time are
    /// forgotten: the hello may put them off time.</summary>
    private void DisbelieveAllOffTime()
    {
        foreach (var (source, clock) in _sources)
        {
            if (!clock.OnTime) CollectionsMarshal.GetValueRefOrNullRef(_sources, source).Disbelieved = true;
        }
        ForgetAllButDisbelieved();
    }

    private void ForgetAllButDisbelieved()
    {
        foreach (var (source, clock) in _sources)
        {
            if (!clock.Disbelieved) _sources.Remove(source);
        }
    }
}
