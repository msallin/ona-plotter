using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>The rows of a walk through the days. It goes forward only, so
/// the midnight to come is computed once a day.</summary>
internal sealed class DayRows
{
    private readonly TimeZoneInfo _zone;
    private readonly List<Day> _rows = [];
    private DateTime _date;         // in the zone
    private DateTime _nextStart;    // UTC

    public DayRows(TimeZoneInfo zone, DateTime startUtc)
    {
        _zone = zone;
        _date = TimeZoneInfo.ConvertTimeFromUtc(startUtc, zone).Date;
        _nextStart = StartOfDayUtc(_date.AddDays(1), zone);
    }

    /// <summary>The day the walk is at.</summary>
    public Day Current
    {
        get
        {
            if (_rows.Count == 0 || _rows[^1].Date != _date) _rows.Add(new Day(_date));
            return _rows[^1];
        }
    }

    public void MoveTo(DateTime utc)
    {
        while (_nextStart <= utc)
        {
            _date = _date.AddDays(1);
            _nextStart = StartOfDayUtc(_date.AddDays(1), _zone);
        }
    }

    /// <summary>Adds the step from the time the walk is at to another, each
    /// day its share.</summary>
    public void AddStep(DateTime fromUtc, DateTime toUtc, double metres, bool isStationary)
    {
        // Read only when a day starts within the step, which then takes time.
        double metresPerSecond = metres / (toUtc - fromUtc).TotalSeconds;
        while (_nextStart < toUtc)
        {
            double before = (_nextStart - fromUtc).TotalSeconds * metresPerSecond;
            Current.Add(_nextStart - fromUtc, before, isStationary);
            metres -= before;
            fromUtc = _nextStart;
            MoveTo(fromUtc);
        }
        Current.Add(toUtc - fromUtc, metres, isStationary);
    }

    public IReadOnlyList<DailyStats> LatestFirst() => [.. _rows.Select(d => d.ToStats()).Reverse()];

    /// <summary>The first instant of a day. The clocks may change at
    /// midnight: then there are two of them, or none.</summary>
    private static DateTime StartOfDayUtc(DateTime date, TimeZoneInfo zone)
    {
        while (zone.IsInvalidTime(date)) date = date.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(date) ? zone.GetAmbiguousTimeOffsets(date).Max() : zone.GetUtcOffset(date);
        return DateTime.SpecifyKind(date - offset, DateTimeKind.Utc);
    }
}

/// <summary>A row while it is summed up.</summary>
internal sealed class Day(DateTime date)
{
    private double _movingSeconds, _stationarySeconds, _metres;
    private double? _maxSog;

    public DateTime Date => date;
    public int TripCount { get; set; }

    public void SeeSog(TrackPoint point) => _maxSog = Readings.MaxOf(_maxSog, point.Extremes?.SpeedOverGroundMax);

    public void Add(TimeSpan time, double metres, bool isStationary)
    {
        if (isStationary) _stationarySeconds += time.TotalSeconds;
        else _movingSeconds += time.TotalSeconds;
        _metres += metres;
    }

    public DailyStats ToStats() => new(
        LocalDate: date,
        TripCount: TripCount,
        MovingDurationSeconds: _movingSeconds,
        StationaryDurationSeconds: _stationarySeconds,
        DistanceMetres: _metres,
        MaxSogMs: _maxSog,
        AvgSogMs: _movingSeconds > 0 ? _metres / _movingSeconds : null);
}
