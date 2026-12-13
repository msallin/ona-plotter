using OnaPlotter.Models;

namespace OnaPlotter.Services.Weather;

/// <summary>
/// Point forecasts by ~5 km grid cell, shared by the own-position
/// forecast, the per-waypoint route forecast and "Forecast here", so the
/// three never ask the server twice for the same place within the
/// refresh window. Cells are 0.05° squares (about 5.5 km north-south,
/// less east-west away from the equator), matching the provider plugins'
/// own caching resolution (open-meteo caches per geohash-5 cell).
/// Least-recently-used entries beyond <see cref="Capacity"/> are dropped.
/// Thread-safe.
/// </summary>
public sealed class PointForecastCache
{
    internal const double CellDegrees = 0.05;
    internal const int Capacity = 64;

    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<(int Lat, int Lon), LinkedListNode<Entry>> _byCell = [];
    // Most recently used first.
    private readonly LinkedList<Entry> _lru = new();

    public PointForecastCache(TimeProvider time) => _time = time;

    private sealed record Entry((int Lat, int Lon) Cell, IReadOnlyList<WeatherPoint> Points, DateTime FetchedUtc, int Count);

    /// <summary>Number of cells held.</summary>
    public int Count
    {
        get { lock (_gate) return _byCell.Count; }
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
                points = node.Value.Points;
                fetchedUtc = node.Value.FetchedUtc;
                return true;
            }
        }
        points = [];
        fetchedUtc = default;
        return false;
    }

    /// <summary>Drops every cell.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _byCell.Clear();
            _lru.Clear();
        }
    }

    /// <summary>Stores the points fetched for the position with
    /// <paramref name="count"/> requested records, replacing the cell's
    /// previous entry.</summary>
    public void Put(double lat, double lon, int count, IReadOnlyList<WeatherPoint> points, DateTime fetchedUtc)
    {
        var cell = CellOf(lat, lon);
        lock (_gate)
        {
            if (_byCell.Remove(cell, out var old)) _lru.Remove(old);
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
