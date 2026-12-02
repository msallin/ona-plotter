namespace OnaPlotter.Models;

/// <summary>
/// The last few gaps between consecutive reports from a periodic
/// publisher, so a consumer can tell how often it really refreshes. The
/// shortest recent gap is the estimate: one late report (a dropped delta,
/// a busy server) then doesn't stretch a freshness window, and a too-short
/// estimate only hands data back sooner, never later.
/// <code>
/// gaps 10 s, 10 s, 95 s, 10 s -> Shortest = 10 s
/// </code>
/// </summary>
public sealed class RefreshGapHistory
{
    /// <summary>How many recent gaps count.</summary>
    public const int Capacity = 5;

    private readonly TimeSpan[] _gaps = new TimeSpan[Capacity];
    private int _count;
    private int _next;

    /// <summary>Shortest of the recent gaps; null before the first.</summary>
    public TimeSpan? Shortest
    {
        get
        {
            if (_count == 0) return null;
            var min = _gaps[0];
            for (int i = 1; i < _count; i++)
                if (_gaps[i] < min) min = _gaps[i];
            return min;
        }
    }

    /// <summary>Records one gap; zero and negative gaps are ignored.</summary>
    public void Add(TimeSpan gap)
    {
        if (gap <= TimeSpan.Zero) return;
        _gaps[_next] = gap;
        _next = (_next + 1) % Capacity;
        if (_count < Capacity) _count++;
    }

    public void Clear()
    {
        _count = 0;
        _next = 0;
    }
}
