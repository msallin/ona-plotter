using OnaPlotter.Models;

namespace OnaPlotter.Services;

/// <summary>
/// Places the timestamps of the server on the client's clock, by the time
/// the server told in its last hello. A Raspberry Pi without RTC or NTP can
/// be minutes off the tablet.
/// <para>The server's clock can be set while it holds values stamped by the
/// old one. Set back, it replays them with timestamps from the future on a
/// new connection, so those don't count as now without more ado. Nor do they
/// later, when its clock shows that time again.
/// <code>
/// hello: 11:50:00, client 12:00:00
/// 11:49:00 -> 11:59:00, Earlier
/// 11:50:20 -> 12:00:20, Live
/// 11:59:00 -> no age: Ahead (Ageless out of the cache)
/// set back from 12:00:00 to 11:50:00, 10 min later:
/// 11:59:00 -> 12:09:00, Live; no age, Ageless out of the cache
/// </code></para>
/// <para>Left wrong until the target's next report: after a step forward a
/// silent target reads older than it is, and one not held yet can go at
/// once; a value from before a step back that wasn't held, stamped with a
/// time the new clock had passed by the hello or passes within
/// <see cref="ReplayTime"/> of it, or repeated live with its old stamp,
/// reads too young by the step; a radar target lost while the link was down
/// stays, with its age, when the clock was set back meanwhile and had passed
/// the time of its last position again by the hello (it goes with the
/// remove window); and the device's own clock set forward counts as a step
/// back.</para>
/// </summary>
internal sealed class ServerTime
{
    /// <summary>How long after a hello the server may still be sending what
    /// it had in its cache.</summary>
    internal static readonly TimeSpan ReplayTime = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _time;
    private long _offsetTicks;
    private long _toldTicks;
    private long _toldAt;
    // The times the server's clock showed twice as it was set back.
    private long _twiceFrom = long.MaxValue;
    private long _twiceTo;

    public ServerTime(TimeProvider time) => _time = time;

    /// <summary>The server told its time. The way it took is part of the
    /// offset, which under-ages values by that much.</summary>
    /// <returns>How far the server's clock is behind the client's.</returns>
    public TimeSpan Told(DateTime serverUtc)
    {
        long offset = UtcNow().Ticks - serverUtc.Ticks;
        if (_toldTicks != 0)
        {
            // What it would show now had it not been set. The timer stands
            // still while the device sleeps, and the device's own clock can
            // be set: the later one misses no time shown twice.
            long unset = Math.Max(_toldTicks + _time.GetElapsedTime(_toldAt).Ticks,
                UtcNow().Ticks - _offsetTicks);
            if (unset - serverUtc.Ticks > Observation.ClearGap.Ticks)
            {
                Volatile.Write(ref _twiceFrom, Math.Min(_twiceFrom, serverUtc.Ticks));
                Volatile.Write(ref _twiceTo, Math.Max(_twiceTo, unset));
            }
        }
        Volatile.Write(ref _offsetTicks, offset);
        Volatile.Write(ref _toldAt, _time.GetTimestamp());
        Volatile.Write(ref _toldTicks, serverUtc.Ticks);
        return new TimeSpan(offset);
    }

    /// <summary>True while what arrives may be out of the server's cache.</summary>
    public bool IsReplaying =>
        Volatile.Read(ref _toldTicks) != 0 && _time.GetElapsedTime(Volatile.Read(ref _toldAt)) < ReplayTime;

    /// <summary>True for a timestamp the server's clock showed twice, as it
    /// was set back in between.</summary>
    public bool WasShownTwice(long serverTicks) =>
        serverTicks >= Volatile.Read(ref _twiceFrom) && serverTicks <= Volatile.Read(ref _twiceTo);

    /// <summary>How long ago <paramref name="serverUtc"/> was; negative when
    /// it reads as the future.</summary>
    public TimeSpan AgeOf(DateTime serverUtc) =>
        new(UtcNow().Ticks - Volatile.Read(ref _offsetTicks) - serverUtc.Ticks);

    /// <summary>When a value with the timestamp <paramref name="serverUtc"/>
    /// was observed; now without one.</summary>
    /// <param name="cached">True for one that was asked of the server's
    /// cache; what the server sends after a hello is known to be.</param>
    public Observation Place(DateTime? serverUtc, bool cached = false)
    {
        var now = UtcNow();
        if (serverUtc is not { } ts) return new Observation(now);
        long ticks = ts.Ticks + Volatile.Read(ref _offsetTicks);
        var kind = ts.Ticks < Volatile.Read(ref _toldTicks) ? ObservationKind.Earlier : ObservationKind.Live;
        if (ticks > now.Ticks + Observation.ClearGap.Ticks)
        {
            kind = cached || IsReplaying ? ObservationKind.Ageless : ObservationKind.Ahead;
        }
        else if ((cached || kind == ObservationKind.Earlier) && WasShownTwice(ts.Ticks))
        {
            kind = ObservationKind.Ageless;
        }
        var utc = ticks >= now.Ticks ? now
            : ticks <= DateTime.MinValue.Ticks ? DateTime.MinValue
            : new DateTime(ticks, DateTimeKind.Utc);
        return new Observation(utc, ts.Ticks, kind);
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;
}
