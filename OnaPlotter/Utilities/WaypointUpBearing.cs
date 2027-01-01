using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// The angle a waypoint-up chart turns by: the true bearing from the own fix to
/// the next point.
/// <para>Close to the point it is held at the bearing the boat came in with.
/// Abeam of a mark at 6 kn the bearing turns about 1° a second at 0.1 nm and
/// ever faster closer in, and the GPS scatter adds to that: the chart would
/// spin while the helm rounds. On a leg shorter than 0.1 nm the bearing is
/// taken once, at its start.</para>
/// <para>The hold ends when another next point comes or the boat has clearly
/// left the held one (<see cref="NavigationData.HasLeft"/>). It outlives the
/// course: the replay after a reconnect clears the course for a moment and
/// sends the same point again, and so does the Undo of a Stop. So a new course
/// to the point, set without having left it, has the old bearing up.</para>
/// <para>A stale fix gives no angle either, and a held one stays.
/// Allocation free.</para>
/// </summary>
public sealed class WaypointUpBearing
{
    /// <summary>The bearing is held this close to the next point, 0.1 nm.</summary>
    public static readonly double HoldMeters = Unit.NauticalMiles.ToSi(0.1);

    // The held bearing, radians true, and the point it is of; null while none
    // is held.
    private (double Rad, (double Lat, double Lon) Waypoint)? _held;

    /// <summary>The angle for this tick, radians true in [0, 2π).</summary>
    /// <param name="fix">The live fix; null without one or while it is
    /// stale.</param>
    /// <param name="waypoint">The next point; null without a course.</param>
    /// <returns>Null without a fix or a next point, or with one that is not
    /// finite.</returns>
    public double? Update((double Lat, double Lon)? fix, (double Lat, double Lon)? waypoint)
    {
        // Also without a course: the boat may sail away before it is back.
        if (fix is { } at && _held is { } left
            && NavigationData.HasLeft(
                GeoMath.HaversineMeters(at.Lat, at.Lon, left.Waypoint.Lat, left.Waypoint.Lon), HoldMeters))
            _held = null;

        if (waypoint is not { } to) return null;
        if (_held is { } other && !NavigationData.IsSameWaypoint(other.Waypoint, to)) _held = null;
        if (fix is not { } from) return null;

        double distance = GeoMath.HaversineMeters(from.Lat, from.Lon, to.Lat, to.Lon);
        if (!double.IsFinite(distance)) return null;
        if (_held is { } held) return held.Rad;
        double rad = GeoMath.BearingDeg(from.Lat, from.Lon, to.Lat, to.Lon) * GeoMath.DegToRad;
        if (distance <= HoldMeters) _held = (rad, to);
        return rad;
    }
}
