namespace OnaPlotter.Models;

/// <summary>
/// One day of the daily breakdown on the Stats page, from midnight to midnight
/// of the helm's clock. A stay or a trip over midnight is on each of its days
/// with its share, so no day has more hours than it has. SI units, as in
/// <see cref="StatsTotals"/>.
/// </summary>
/// <param name="LocalDate">The day; its midnight, of no
/// <see cref="DateTimeKind"/> so that nothing converts it.</param>
/// <param name="TripCount">Trips that started on this day. One that goes on
/// from the day before is not counted again.</param>
/// <param name="MovingDurationSeconds">Time under way.</param>
/// <param name="StationaryDurationSeconds">Time at rest.</param>
/// <param name="DistanceMetres">Distance under way.</param>
/// <param name="MaxSogMs">Peak SOG, at rest too.</param>
/// <param name="AvgSogMs">Distance over the time under way; null without
/// any.</param>
public sealed record DailyStats(
    DateTime LocalDate,
    int TripCount,
    double MovingDurationSeconds,
    double StationaryDurationSeconds,
    double DistanceMetres,
    double? MaxSogMs,
    double? AvgSogMs);
