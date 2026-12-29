namespace OnaPlotter.Models;

/// <summary>
/// One row in the per-day breakdown that the <c>/stats</c> page
/// optionally renders beneath the totals. Same fields as the page-
/// level <see cref="StatsTotals"/>, scoped to a single calendar day
/// in the helm's local timezone.
/// <para>
/// Why local-day rather than UTC: the helm reads "Saturday April 19"
/// and expects the row to cover what they did on that day of their wall
/// clock. A stay or a trip over midnight is on each of its days with its
/// share, so no day has more hours than it has.
/// </para>
/// </summary>
/// <param name="LocalDate">The calendar date in the helm's timezone
/// (midnight, kind=Unspecified so the UI renders without
/// re-converting).</param>
/// <param name="TripCount">Trips that started on this day. One that goes on
/// from the day before is not counted again.</param>
/// <param name="MovingDurationSeconds">Time under way on this day.</param>
/// <param name="StationaryDurationSeconds">Time at rest on this day.</param>
/// <param name="DistanceMetres">Distance under way on this day. Stays
/// excluded - same discipline as
/// <see cref="StatsTotals.TotalDistanceMetres"/>.</param>
/// <param name="MaxSogMs">Peak SOG observed on this day. Considers
/// stays too (a momentary surge inside a stationary "ferry-wash"
/// segment is still a real reading), matching the page-level
/// MaxSogMs definition.</param>
/// <param name="AvgSogMs">Distance over moving time for this day.
/// Null when no moving time on the day.</param>
public sealed record DailyStats(
    DateTime LocalDate,
    int TripCount,
    double MovingDurationSeconds,
    double StationaryDurationSeconds,
    double DistanceMetres,
    double? MaxSogMs,
    double? AvgSogMs);
