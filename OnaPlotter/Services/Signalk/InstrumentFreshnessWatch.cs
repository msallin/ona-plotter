using OnaPlotter.Models;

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
/// </summary>
internal sealed class InstrumentFreshnessWatch : IDisposable
{
    /// <summary>How often the ages are checked. A channel turns stale on
    /// screen at most this long after its threshold: 5 % of the shortest
    /// one (heading, 5 s). The check is a handful of integer compares.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(250);

    private readonly NavigationData _data;
    private readonly Action _onChanged;
    private readonly ITimer _timer;

    public InstrumentFreshnessWatch(NavigationData data, TimeProvider time, Action onChanged)
    {
        _data = data;
        _onChanged = onChanged;
        _timer = time.CreateTimer(static state => ((InstrumentFreshnessWatch)state!).Check(),
            this, CheckInterval, CheckInterval);
    }

    internal void Check()
    {
        if (_data.RefreshFreshness()) _onChanged();
    }

    public void Dispose() => _timer.Dispose();
}
