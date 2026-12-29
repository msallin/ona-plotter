namespace OnaPlotter.Engine;

/// <summary>
/// Tells when work that is waited for has made no progress for
/// <paramref name="timeoutMs"/>, once until nothing is waited for or
/// <see cref="Restart"/>. In frame time.
/// </summary>
internal sealed class StallWatch(double timeoutMs)
{
    private double _progressMs;
    private bool _reported;

    /// <summary>Something came in at <paramref name="t"/>; an earlier time
    /// than the last one changes nothing.</summary>
    public void Progress(double t)
    {
        if (t > _progressMs) _progressMs = t;
    }

    /// <summary>A whole timeout from <paramref name="t"/> on, and a stall
    /// is told again.</summary>
    public void Restart(double t)
    {
        _progressMs = t;
        _reported = false;
    }

    /// <summary>The state at <paramref name="t"/>, given whether anything is
    /// waited for: when it will have <paramref name="stalled"/>, or null with
    /// nothing to wait for and once the stall was told.</summary>
    public double? Check(double t, bool waiting, out bool stalled)
    {
        stalled = false;
        if (!waiting)
        {
            Restart(t);
            return null;
        }
        if (_reported) return null;
        double deadline = _progressMs + timeoutMs;
        if (t < deadline) return deadline;
        stalled = _reported = true;
        return null;
    }
}
