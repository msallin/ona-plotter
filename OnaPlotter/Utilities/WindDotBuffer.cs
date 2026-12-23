using System.Runtime.InteropServices;

namespace OnaPlotter.Utilities;

/// <summary>
/// The wind rose's samples, oldest first. Each has a number that it keeps
/// while others come and go at the ends, so the rose can tell which dots it
/// has drawn already:
/// <code>
/// Add x3          0 1 2
/// Prepend x2      -2 -1 0 1 2
/// EvictBefore     -1 0 1 2
/// </code>
/// </summary>
public sealed class WindDotBuffer
{
    private readonly List<WindDot> _dots = [];
    private long _first;
    private int _reorders;

    public int Count => _dots.Count;

    public WindDot this[long number] => _dots[(int)(number - _first)];

    /// <summary>Adds a sample, normally the newest. One older than the last
    /// (the clock was set back) goes where its time belongs.</summary>
    public void Add(WindDot dot)
    {
        if (_dots.Count == 0 || dot.Time >= _dots[^1].Time)
        {
            _dots.Add(dot);
            return;
        }
        _dots.Insert(IndexOfFirstAtOrAfter(dot.Time), dot);
        _reorders++;
    }

    /// <summary>Puts recorded samples before the ones held. Those that
    /// overlap them are skipped: the buffer has that stretch already.</summary>
    public void Prepend(IEnumerable<WindDot> recorded)
    {
        var before = _dots.Count > 0 ? _dots[0].Time : DateTime.MaxValue;
        var older = recorded.Where(d => d.Time < before).OrderBy(d => d.Time).ToList();
        _dots.InsertRange(0, older);
        _first -= older.Count;
    }

    public void EvictBefore(DateTime cutoff)
    {
        int stale = IndexOfFirstAtOrAfter(cutoff);
        if (stale == 0) return;
        _dots.RemoveRange(0, stale);
        _first += stale;
    }

    /// <summary>
    /// The dots to draw for the samples from <paramref name="cutoff"/> on,
    /// thinned to about <paramref name="maxDots"/>. Thinning keeps the
    /// numbers divisible by the stride, so a dot stays drawn or left out
    /// while the window slides over it; counting from the window's edge
    /// would swap every dot for a neighbour each time one leaves.
    /// </summary>
    public WindDotRange Visible(DateTime cutoff, int maxDots)
    {
        int from = IndexOfFirstAtOrAfter(cutoff);
        int count = _dots.Count - from;
        if (count == 0) return WindDotRange.Empty;
        int stride = (count + maxDots - 1) / maxDots;
        long first = RoundUp(_first + from, stride);
        long end = RoundUp(_first + _dots.Count, stride);
        return first < end ? new WindDotRange(first, end, stride, _reorders) : WindDotRange.Empty;
    }

    private static long RoundUp(long number, int stride)
    {
        long rest = number % stride;
        return rest == 0 ? number : rest > 0 ? number + stride - rest : number - rest;
    }

    private int IndexOfFirstAtOrAfter(DateTime time)
    {
        var dots = CollectionsMarshal.AsSpan(_dots);
        int low = 0, high = dots.Length;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (dots[middle].Time < time) low = middle + 1;
            else high = middle;
        }
        return low;
    }
}

/// <summary>
/// Which dots of a <see cref="WindDotBuffer"/> are drawn: the numbers from
/// <paramref name="First"/> up to but not including <paramref name="End"/>,
/// <paramref name="Stride"/> apart. Equal ranges of one buffer draw the same
/// dots, unless the buffer ran empty in between and was filled from older ones.
/// </summary>
/// <param name="Reorders">How often a sample went in between others, which
/// moves the numbers after it.</param>
public readonly record struct WindDotRange(long First, long End, int Stride, int Reorders)
{
    public static WindDotRange Empty { get; } = new(0, 0, 1, 0);

    public IEnumerable<long> Numbers
    {
        get
        {
            for (long n = First; n < End; n += Stride) yield return n;
        }
    }
}
