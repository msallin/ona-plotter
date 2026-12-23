using System.Runtime.InteropServices;

namespace OnaPlotter.Utilities;

/// <summary>How a <see cref="LogGate"/> lets events through.</summary>
public enum LogGateMode : byte
{
    /// <summary>The first event since the gate was made or last
    /// <see cref="LogGate.Recover">recovered</see>; the default, so a
    /// <c>default(LogGate)</c> (a dictionary entry made on first use) is
    /// one.</summary>
    UntilRecovered = 0,
    /// <summary>The first event ever; <see cref="LogGate.Recover"/> does
    /// not re-arm it.</summary>
    Once = 1,
    /// <summary>The first few events in full, then every Nth with the
    /// count.</summary>
    EveryNth = 2,
    /// <summary>At most one event per interval of the caller's clock.</summary>
    Interval = 3,
}

/// <summary>
/// Decides whether a repeated failure or warning is logged, so a path that
/// fails 60 times a second (a frame), once a second (a data tick) or per
/// spoke logs a bounded number of lines and still says how many it kept
/// quiet. One instance per thing logged, owned by whoever logs it: a field
/// (a struct, so no allocation), or a dictionary value for failures keyed
/// at run time (<see cref="System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault"/>
/// gives a ref to a fresh <see cref="LogGateMode.UntilRecovered"/> gate).
/// Never shared through a static, so two maps, two radars or two tests
/// never spend each other's budget.
/// <para>Example, <see cref="EveryNth"/>(3, 100): events 1, 2, 3, 100, 200,
/// ... pass; <see cref="Count"/> is the total so far.</para>
/// <para>Not thread safe: the owner calls it from its one dispatcher.</para>
/// </summary>
public struct LogGate
{
    private readonly long _every;
    private readonly int _first;
    private long _lastAt;
    private long _quiet;
    private bool _passed;

    private LogGate(LogGateMode mode, int first, long every)
    {
        Mode = mode;
        _first = first;
        _every = every;
    }

    public LogGateMode Mode { get; }

    /// <summary>Events seen (passed or not) since the gate was made or last
    /// recovered.</summary>
    public long Count { get; private set; }

    /// <summary>Events kept quiet between the previous event that passed
    /// and the latest one: what the line logged for that one reports.</summary>
    public long Suppressed { get; private set; }

    /// <summary>Passes the first event, then none until <see cref="Recover"/>.</summary>
    public static LogGate UntilRecovered() => default;

    /// <summary>Passes the first event ever.</summary>
    public static LogGate Once() => new(LogGateMode.Once, 0, 0);

    /// <summary>Passes the first <paramref name="first"/> events, then every
    /// <paramref name="every"/>th (by <see cref="Count"/>).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="first"/>
    /// is negative or <paramref name="every"/> is not positive.</exception>
    public static LogGate EveryNth(int first, int every)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(first);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(every);
        return new LogGate(LogGateMode.EveryNth, first, every);
    }

    /// <summary>Passes an event when none passed in the last
    /// <paramref name="interval"/>, read on a clock of
    /// <paramref name="timestampFrequency"/> ticks per second (a
    /// <see cref="TimeProvider"/>'s <see cref="TimeProvider.TimestampFrequency"/>).</summary>
    /// <exception cref="ArgumentOutOfRangeException">A negative interval or
    /// a frequency that is not positive.</exception>
    public static LogGate Interval(TimeSpan interval, long timestampFrequency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timestampFrequency);
        return new LogGate(LogGateMode.Interval, 0, (long)(interval.TotalSeconds * timestampFrequency));
    }

    /// <summary>Counts an event and returns whether to log it (then
    /// <see cref="Suppressed"/> is the number kept quiet before it).</summary>
    /// <exception cref="InvalidOperationException">An
    /// <see cref="LogGateMode.Interval"/> gate, which needs the time
    /// (<see cref="ShouldLog(long)"/>).</exception>
    public bool ShouldLog()
    {
        if (Mode == LogGateMode.Interval) throw new InvalidOperationException("an interval gate needs the time of the event");
        return ShouldLog(0);
    }

    /// <summary><see cref="ShouldLog()"/> for an event at
    /// <paramref name="now"/>, the caller's timestamp (read by
    /// <see cref="LogGateMode.Interval"/>; the other modes ignore it).</summary>
    public bool ShouldLog(long now)
    {
        Count++;
        bool pass = Mode switch
        {
            LogGateMode.UntilRecovered or LogGateMode.Once => !_passed,
            LogGateMode.EveryNth => Count <= _first || Count % _every == 0,
            LogGateMode.Interval => !_passed || now - _lastAt >= _every,
            _ => throw new InvalidOperationException($"unknown log gate mode {Mode}"),
        };
        if (!pass)
        {
            _quiet++;
            return false;
        }
        Suppressed = _quiet;
        _quiet = 0;
        _passed = true;
        _lastAt = now;
        return true;
    }

    /// <summary>The failure is over: the next event passes again (all
    /// modes but <see cref="LogGateMode.Once"/>) and the counts start over.</summary>
    public void Recover()
    {
        if (Mode == LogGateMode.Once) return;
        _passed = false;
        Count = 0;
        Suppressed = 0;
        _quiet = 0;
    }
}

/// <summary>
/// <see cref="LogGate"/>s keyed at run time (a JS function, a failure
/// kind): each key gets a <see cref="LogGateMode.UntilRecovered"/> gate on
/// its first failure.
/// </summary>
public static class LogGates
{
    /// <summary>Counts a failure of <paramref name="key"/>; true for the
    /// first since it last recovered.</summary>
    public static bool ShouldLog(this Dictionary<string, LogGate> gates, string key) =>
        CollectionsMarshal.GetValueRefOrAddDefault(gates, key, out _).ShouldLog();

    /// <summary><paramref name="key"/> worked: its next failure is logged.</summary>
    public static void Recover(this Dictionary<string, LogGate> gates, string key) => gates.Remove(key);
}
