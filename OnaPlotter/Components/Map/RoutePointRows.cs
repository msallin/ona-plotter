using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Map;

/// <summary>One point in the list of a route's points.</summary>
/// <param name="Index">Its 0-based index.</param>
/// <param name="Label">Its name and description; null without any.</param>
/// <param name="LegMeters">Length of the leg that ends there; null for the
/// first point.</param>
/// <param name="Progress">How far and how long to it. For a saved route its
/// distance from the start.</param>
public readonly record struct RoutePointRow(int Index, string? Label, double? LegMeters, PointProgress Progress);

/// <summary>
/// The rows of the list of a route's points. They are worked out on every data
/// tick while the list is open, so they are filled in place, and
/// <see cref="Update"/> tells whether anything the helm reads has changed.
/// </summary>
public sealed class RoutePointRows
{
    private RoutePoints? _points;
    private Unit? _distance;
    private RoutePointRow[] _all = [];

    /// <summary>Every point, in the route's order.</summary>
    public IReadOnlyList<RoutePointRow> All => _all;

    /// <summary>The local time the times count from.</summary>
    public DateTimeOffset AsOf { get; private set; }

    /// <summary>Takes the route and the boat as they are now.</summary>
    /// <param name="points">The route; null when it cannot be told now.</param>
    /// <param name="boat">The boat's way to the next waypoint; not used for a
    /// saved route.</param>
    /// <param name="nowLocal">Local time.</param>
    /// <param name="distance">The unit the distances are read in.</param>
    /// <returns>Whether the list reads differently.</returns>
    public bool Update(RoutePoints? points, in RouteApproach boat, DateTimeOffset nowLocal, Unit distance)
    {
        bool changed = !ReferenceEquals(points, _points) || distance != _distance;
        _distance = distance;
        _points = points;
        if (points is null)
        {
            _all = [];
            return changed;
        }
        if (_all.Length != points.Coords.Length) _all = new RoutePointRow[points.Coords.Length];
        // An arrival on another day than today is shown with its date.
        changed |= nowLocal.Date != AsOf.Date;
        var progress = points.Next is { } next ? new RoutePointProgress(points.Along, next, boat) : default;
        for (int i = 0; !changed && i < _all.Length; i++) changed = !ReadsTheSame(_all[i].Progress, ProgressAt(i), nowLocal, distance);
        if (!changed) return false;
        for (int i = 0; i < _all.Length; i++)
            _all[i] = new(i, points.Labels?[i], i > 0 ? points.Along[i] - points.Along[i - 1] : null, ProgressAt(i));
        AsOf = nowLocal;
        return true;

        PointProgress ProgressAt(int i) => points.Next is null ? new(points.Along[i], null) : progress.At(i);
    }

    private bool ReadsTheSame(in PointProgress shown, in PointProgress now, DateTimeOffset nowLocal, Unit distance) =>
        Hundredths(shown.Meters, distance) == Hundredths(now.Meters, distance)
        && Minutes(shown.Seconds) == Minutes(now.Seconds)
        && Arrival(shown.Seconds, AsOf) == Arrival(now.Seconds, nowLocal);

    // No distance shows more than two decimals (Unit.Text).
    private static long? Hundredths(double? meters, Unit distance) =>
        meters is { } m ? (long)Math.Round(distance.FromSi(m) * 100) : null;

    // As Format.Interval and Format.Eta cut them.
    private static long? Minutes(double? seconds) => seconds is { } s ? (long)(s / 60) : null;

    private static long? Arrival(double? seconds, DateTimeOffset from) =>
        seconds is { } s ? from.AddSeconds(s).Ticks / TimeSpan.TicksPerMinute : null;
}
