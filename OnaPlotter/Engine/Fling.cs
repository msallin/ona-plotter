namespace OnaPlotter.Engine;

/// <summary>
/// The coast after a drag: the last samples of the pan give its speed, and
/// its way runs along an ease-out curve. <see cref="Add"/> the pan's samples,
/// <see cref="TryStart"/> at the lift, then <see cref="Step"/> once a frame.
/// A finger that stopped more than <see cref="InertiaWindowMs"/> before
/// lifting leaves one sample and no coast. The values are the ones the
/// helm's hands know: change none without a trial on the water. Allocates
/// nothing after it is built.
/// </summary>
internal sealed class Fling
{
    /// <summary>Pan samples older than this before the newest event are
    /// dropped; at least one is kept.</summary>
    public const double InertiaWindowMs = 50;

    /// <summary>How fast a coast slows, px/s^2.</summary>
    public const double InertiaDeceleration = 3400;

    /// <summary>The coast's shape: it follows
    /// <c>1 - (1 - t)^(1 / easeLinearity)</c>.</summary>
    public const double EaseLinearity = 0.2;

    /// <summary>Cap on the fling speed, px/s. It bounds a coast computed from
    /// two samples a fraction of a millisecond apart.</summary>
    public const double InertiaMaxSpeed = 8000;

    // Ring buffer size for pan samples; far more than a 50 ms window holds
    // at any input rate a browser delivers.
    private const int SampleCapacity = 64;

    private readonly double[] _sampleT = new double[SampleCapacity];
    private readonly ScreenPoint[] _sampleP = new ScreenPoint[SampleCapacity];
    private int _sampleStart;
    private int _sampleCount;

    private double _startT;
    private double _durationMs;
    private ScreenPoint _offset;
    private double _applied;

    /// <summary>Forgets the samples; a coast under way is not touched.</summary>
    public void Clear()
    {
        _sampleStart = 0;
        _sampleCount = 0;
    }

    /// <summary>The pan was at <paramref name="p"/> at time
    /// <paramref name="t"/> (ms).</summary>
    public void Add(double t, ScreenPoint p)
    {
        if (_sampleCount == SampleCapacity) DropOldest();
        int i = (_sampleStart + _sampleCount) % SampleCapacity;
        _sampleT[i] = t;
        _sampleP[i] = p;
        _sampleCount++;
        Prune(t);
    }

    /// <summary>
    /// Works out the coast of a lift at time <paramref name="t"/>: the speed
    /// from the first to the last sample left, scaled by
    /// <see cref="EaseLinearity"/>; it lasts speed / (deceleration *
    /// easeLinearity) and travels half of speed * duration. False when there
    /// is nothing to coast: too few samples, no movement, or a way that rounds
    /// to no pixel.
    /// </summary>
    public bool TryStart(double t)
    {
        Prune(t);
        if (_sampleCount < 2) return false;
        int first = _sampleStart;
        int last = (_sampleStart + _sampleCount - 1) % SampleCapacity;
        double durationS = (_sampleT[last] - _sampleT[first]) / 1000.0;
        if (durationS <= 0) return false;
        var dir = _sampleP[last] - _sampleP[first];
        double sx = dir.X * EaseLinearity / durationS;
        double sy = dir.Y * EaseLinearity / durationS;
        double speed = Math.Sqrt(sx * sx + sy * sy);
        if (speed <= 0) return false;
        // `speed` is already scaled by easeLinearity, so is the cap.
        double limited = Math.Min(speed, InertiaMaxSpeed * EaseLinearity);
        sx *= limited / speed;
        sy *= limited / speed;
        double decelS = limited / (InertiaDeceleration * EaseLinearity);
        var offset = new ScreenPoint(sx * decelS / 2, sy * decelS / 2);
        if (Math.Round(offset.X) == 0 && Math.Round(offset.Y) == 0) return false;
        _startT = t;
        _durationMs = decelS * 1000.0;
        _offset = offset;
        _applied = 0;
        return true;
    }

    /// <summary>The part <paramref name="by"/> of the way since the last step,
    /// up to time <paramref name="t"/>. False once the coast is done; that
    /// last step still has its part.</summary>
    public bool Step(double t, out ScreenPoint by)
    {
        double tau = Math.Clamp((t - _startT) / _durationMs, 0, 1);
        double eased = 1 - Math.Pow(1 - tau, 1 / EaseLinearity);
        double step = eased - _applied;
        _applied = eased;
        by = step > 0 ? new ScreenPoint(_offset.X * step, _offset.Y * step) : default;
        return tau < 1;
    }

    // Drops samples more than the window older than `t`, keeping at least
    // one.
    private void Prune(double t)
    {
        while (_sampleCount > 1 && t - _sampleT[_sampleStart] > InertiaWindowMs) DropOldest();
    }

    private void DropOldest()
    {
        _sampleStart = (_sampleStart + 1) % SampleCapacity;
        _sampleCount--;
    }
}
