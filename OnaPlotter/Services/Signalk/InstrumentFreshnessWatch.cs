using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// Ages the instrument readings in <see cref="NavigationData"/> while no
/// delta arrives. A dead GPS or wind sensor sends nothing, so nothing
/// else would notice it: every <see cref="CheckInterval"/> this calls
/// <see cref="NavigationData.RefreshFreshness"/> and, when the set of
/// stale channels changed, raises the client's data-changed event, so the
/// chart, the HUD and every page redraw with the stale channels cleared.
/// A fresh reading needs no help: its delta raises the event itself.
/// Composed by <see cref="SignalkClient"/>, which owns staleness.
/// <para>It also notices that the device slept while the page stayed
/// visible, of which the browser says nothing. Each check and each message
/// (<see cref="LookForSleep"/>) looks at both clocks:
/// <code>
/// last look 12:00:00.0, now 12:10:00.2, monotonic +0.2 s -> slept
/// last look 12:00:00.0, now 12:10:00.0, monotonic +600 s -> slept (its clock runs on)
/// </code>
/// A page stalled that long counts too, what queued up meanwhile being as
/// old. So does a wall clock set forward: every instrument then reads stale
/// for an update or two. One set back hides as much of a sleep.</para>
/// </summary>
internal sealed class InstrumentFreshnessWatch : IDisposable
{
    /// <summary>How often the ages are checked. A channel turns stale on
    /// screen at most this long after its threshold: 5 % of the shortest
    /// one (heading, 5 s). The check is a handful of integer compares.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>The monotonic clock missed this much since the last look:
    /// the device slept. Less is within what clock corrections do, and
    /// ages no reading past its threshold by itself.</summary>
    public static readonly TimeSpan MissedBySleep = TimeSpan.FromSeconds(2);

    /// <summary>No look for this long, on whichever clock: longer than a
    /// busy page takes, shorter than a sleep worth the name.</summary>
    public static readonly TimeSpan UnwatchedBySleep = TimeSpan.FromSeconds(10);

    /// <summary>A resume this soon after the last one is the same: the
    /// browser's event and the clocks tell of one waking each.</summary>
    public static readonly TimeSpan SameResume = TimeSpan.FromSeconds(1);

    private readonly NavigationData _data;
    private readonly TimeProvider _time;
    private readonly Action _onResumed;
    private readonly Action _onChanged;
    private readonly ITimer _timer;
    private ClockMoment _lastLook;
    private ClockMoment? _lastResume;

    /// <param name="onResumed">The page is back from a sleep or from the
    /// background, told once; called before the readings are aged.</param>
    /// <param name="onChanged">The set of stale channels changed.</param>
    public InstrumentFreshnessWatch(NavigationData data, TimeProvider time, Action onResumed, Action onChanged)
    {
        _data = data;
        _time = time;
        _onResumed = onResumed;
        _lastLook = ClockMoment.Now(time);
        _onChanged = onChanged;
        _timer = time.CreateTimer(static state => ((InstrumentFreshnessWatch)state!).Check(),
            this, CheckInterval, CheckInterval);
    }

    /// <summary>To be called before a message is worked on: it may have
    /// waited in the browser during a sleep that no check has seen yet.</summary>
    public void LookForSleep() => LookForSleep(ClockMoment.Now(_time));

    private void LookForSleep(ClockMoment now)
    {
        var last = _lastLook;
        _lastLook = now;
        if (now.MissedSince(last, _time) >= MissedBySleep || now.Since(last, _time) >= UnwatchedBySleep)
            Resumed(now);
    }

    /// <summary>The browser says that the page shows again.</summary>
    public void Resumed()
    {
        var now = ClockMoment.Now(_time);
        _lastLook = now;
        Resumed(now);
    }

    private void Resumed(ClockMoment now)
    {
        if (_lastResume is { } last && now.Since(last, _time) < SameResume) return;
        _lastResume = now;
        _onResumed();
    }

    internal void Check()
    {
        var now = ClockMoment.Now(_time);
        LookForSleep(now);
        if (_data.RefreshFreshness(now)) _onChanged();
    }

    public void Dispose() => _timer.Dispose();
}
