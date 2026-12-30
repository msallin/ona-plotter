namespace OnaPlotter.Models;

/// <summary>
/// The totals of a window of the track, for the Stats page. SI units;
/// <see cref="Utilities.Unit"/> converts for the screen. Trips are the moving
/// segments, stays the stationary ones.
/// </summary>
/// <param name="From">Start of the window (UTC) as the helm asked for it,
/// whatever part of it has data.</param>
/// <param name="To">End of it.</param>
/// <param name="TripCount">Number of trips.</param>
/// <param name="TotalDurationSeconds">Length of the window.</param>
/// <param name="MovingDurationSeconds">Time of the trips.</param>
/// <param name="StationaryDurationSeconds">Time of the stays. With that of the
/// trips it is less than the window where data is missing.</param>
/// <param name="TotalDistanceMetres">Distance of the trips. That of a stay is
/// the jitter of the GPS.</param>
/// <param name="MaxTripDistanceMetres">Distance of the longest trip; null
/// without one.</param>
/// <param name="MaxSogMs">Peak SOG, of the stays too, as every peak here; null
/// where the server has none.</param>
/// <param name="AvgSogMs">Distance over time of the trips: right also where a
/// trip has no SOG. Null without a trip.</param>
/// <param name="Best24hMetres">The most distance under way within any 24
/// hours, which may start and end inside a trip; null without a trip.</param>
/// <param name="AvgTwsMs">Mean true wind of the trips, by their time; null
/// where none has any.</param>
/// <param name="MaxTwsMs">Peak true wind.</param>
/// <param name="AvgAwsMs">Mean apparent wind of the trips, by their
/// time.</param>
/// <param name="MaxAwsMs">Peak apparent wind.</param>
public sealed record StatsTotals(
    DateTime From,
    DateTime To,
    int TripCount,
    double TotalDurationSeconds,
    double MovingDurationSeconds,
    double StationaryDurationSeconds,
    double TotalDistanceMetres,
    double? MaxTripDistanceMetres,
    double? MaxSogMs,
    double? AvgSogMs,
    double? Best24hMetres,
    double? AvgTwsMs = null,
    double? MaxTwsMs = null,
    double? AvgAwsMs = null,
    double? MaxAwsMs = null)
{
    /// <summary>How much of the window the stays and trips cover, 0 to 100; 0
    /// for an empty window.</summary>
    public double CoveragePercent => TotalDurationSeconds > 0
        ? Math.Min(100, 100 * (MovingDurationSeconds + StationaryDurationSeconds) / TotalDurationSeconds)
        : 0;

    /// <summary>Seconds of the window without a position fix, never below 0.</summary>
    public double UnknownSeconds =>
        Math.Max(0, TotalDurationSeconds - MovingDurationSeconds - StationaryDurationSeconds);
}
