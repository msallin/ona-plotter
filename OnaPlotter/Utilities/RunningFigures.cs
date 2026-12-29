namespace OnaPlotter.Utilities;

/// <summary>The mean of readings, some of which are missing. Null without
/// any.</summary>
internal struct RunningMean
{
    private double _sum, _weight;

    public void Add(double? reading, double weight = 1)
    {
        if (reading is not { } value) return;
        _sum += value * weight;
        _weight += weight;
    }

    public readonly double? Value => _weight > 0 ? _sum / _weight : null;
}

/// <summary>The mean of directions (radians), from 0 to 2π: that of 350° and
/// 10° is north. Null without any.</summary>
internal struct RunningDirection
{
    private double _sin, _cos;
    private bool _any;

    public void Add(double? reading)
    {
        if (reading is not { } direction) return;
        _sin += Math.Sin(direction);
        _cos += Math.Cos(direction);
        _any = true;
    }

    public readonly double? Value
    {
        get
        {
            if (!_any) return null;
            double mean = Math.Atan2(_sin, _cos);
            return mean < 0 ? mean + Math.Tau : mean;
        }
    }
}

/// <summary>The lower and the higher of two readings that may be missing. Null
/// only without both.</summary>
internal static class Readings
{
    public static double? MinOf(double? a, double? b) => b is null || a <= b ? a : b;
    public static double? MaxOf(double? a, double? b) => b is null || a >= b ? a : b;
}
