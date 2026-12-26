using OnaPlotter.Models;

namespace OnaPlotter.Services.Weather;

/// <summary>
/// Point forecasts by ~5 km grid cell, shared by the own-position
/// forecast, the per-waypoint route forecast, "Forecast here" and the wind
/// on the chart, so they never ask the server twice for the same place within the
/// refresh window. Cells are 0.05° squares (about 5.5 km north-south,
/// less east-west away from the equator), matching the provider plugins'
/// own caching resolution (open-meteo caches per geohash-5 cell).
/// Least-recently-used entries beyond <see cref="Capacity"/> are dropped.
/// Thread-safe.
/// </summary>
public sealed class PointForecastCache
{
    internal const double CellDegrees = 0.05;
    /// <summary>Room for a few views of the wind on the chart
    /// (<see cref="ForecastLattice.MaxPoints"/> each) beside the
    /// rest.</summary>
    internal const int Capacity = 256;

    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<(int Lat, int Lon), LinkedListNode<Entry>> _byCell = [];
    // Most recently used first.
    private readonly LinkedList<Entry> _lru = new();
    private int _generation;

    public PointForecastCache(TimeProvider time) => _time = time;

    private sealed record Entry((int Lat, int Lon) Cell, IReadOnlyList<WeatherPoint> Points, DateTime FetchedUtc, int Count);

    /// <summary>Number of cells held.</summary>
    public int Count
    {
        get { lock (_gate) return _byCell.Count; }
    }

    /// <summary>Counts the <see cref="Clear"/>s, for a caller that asks the
    /// server and stores the answer later (<see cref="Put"/>).</summary>
    public int Generation
    {
        get { lock (_gate) return _generation; }
    }

    /// <summary>
    /// The points held for the cell containing the position, when they
    /// were fetched with at least <paramref name="minCount"/> records and
    /// are younger than <paramref name="maxAge"/>. Exclusive, so a caller
    /// refreshing every <paramref name="maxAge"/> gets a fresh fetch, not
    /// the entry it is replacing.
    /// </summary>
    public bool TryGet(double lat, double lon, int minCount, TimeSpan maxAge,
        out IReadOnlyList<WeatherPoint> points, out DateTime fetchedUtc)
    {
        if (TryGet(lat, lon, minCount, maxAge, out var held))
        {
            (points, fetchedUtc) = (held.Points, held.FetchedUtc);
            return true;
        }
        points = [];
        fetchedUtc = default;
        return false;
    }

    /// <summary>The same, with the number of records it was fetched
    /// with.</summary>
    public bool TryGet(double lat, double lon, int minCount, TimeSpan maxAge, out HeldForecast held)
    {
        var cell = CellOf(lat, lon);
        var now = _time.GetUtcNow().UtcDateTime;
        lock (_gate)
        {
            if (_byCell.TryGetValue(cell, out var node)
                && node.Value.Count >= minCount
                && now - node.Value.FetchedUtc < maxAge)
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                held = new HeldForecast(node.Value.Points, node.Value.FetchedUtc, node.Value.Count);
                return true;
            }
        }
        held = default;
        return false;
    }

    /// <summary>Drops every cell.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _generation++;
            _byCell.Clear();
            _lru.Clear();
        }
    }

    /// <summary>Stores the points fetched for the position with
    /// <paramref name="count"/> requested records, replacing the cell's
    /// previous entry, unless that holds more: a reader asks for as many as
    /// are held, so a shorter series is a late answer. Nor when they were asked for in an earlier
    /// <paramref name="generation"/>: what <see cref="Clear"/> forgot does
    /// not come back with a late answer.</summary>
    public void Put(double lat, double lon, int count, IReadOnlyList<WeatherPoint> points, DateTime fetchedUtc,
        int? generation = null)
    {
        var cell = CellOf(lat, lon);
        lock (_gate)
        {
            if (generation is { } asked && asked != _generation) return;
            if (_byCell.TryGetValue(cell, out var old))
            {
                if (old.Value.Count > count) return;
                _lru.Remove(old);
                _byCell.Remove(cell);
            }
            var node = _lru.AddFirst(new Entry(cell, points, fetchedUtc, count));
            _byCell[cell] = node;
            while (_byCell.Count > Capacity)
            {
                var last = _lru.Last!;
                _lru.RemoveLast();
                _byCell.Remove(last.Value.Cell);
            }
        }
    }

    /// <summary>
    /// Grid cell of a position: the nearest multiple of
    /// <see cref="CellDegrees"/> on each axis, as integer steps.
    /// Longitude 180 and -180 are the same meridian and share a cell.
    /// <code>
    /// (47.374, 8.541) -> (947, 171)    (47.376, 8.524) -> (948, 170)
    /// (0.0, 180.0) -> (0, -3600)       (0.0, -180.0) -> (0, -3600)
    /// </code>
    /// </summary>
    internal static (int Lat, int Lon) CellOf(double lat, double lon)
    {
        int steps = (int)Math.Round(360 / CellDegrees);
        int cellLat = (int)Math.Round(lat / CellDegrees);
        int cellLon = (int)Math.Round(lon / CellDegrees);
        if (cellLon >= steps / 2) cellLon -= steps;
        if (cellLon < -steps / 2) cellLon += steps;
        return (cellLat, cellLon);
    }
}

/// <summary>What the cache holds for a cell.</summary>
/// <param name="Points">The hourly records, oldest first.</param>
/// <param name="FetchedUtc">When the server answered.</param>
/// <param name="Count">How many records were asked for.</param>
public readonly record struct HeldForecast(IReadOnlyList<WeatherPoint> Points, DateTime FetchedUtc, int Count);
