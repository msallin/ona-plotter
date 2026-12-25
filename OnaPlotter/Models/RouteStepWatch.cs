namespace OnaPlotter.Models;

/// <summary>
/// Finds the arrival behind a waypoint that the server moved the route on
/// from. A server that does so sends no arrival notification there: only the
/// next leg, and until then the boat's distance to the waypoint.
/// <para>An arrival is a step to the following waypoint of the same route, in
/// the same direction, with the boat at the waypoint left. A step of the
/// helm's from further away is none.</para>
/// <para>The server sends the point index, the next point and the distance
/// each on its own, in any order, up to a subscription period apart. So the
/// step counts once both halves of the leg have changed, and the boat's place
/// is the one before the first of them, remembered as a time: the distance to
/// the next waypoint can come before either.</para>
/// </summary>
internal sealed class RouteStepWatch
{
    /// <summary>The halves of one step come within this time. A change of one
    /// half alone (a waypoint dragged elsewhere) is no step.</summary>
    private static readonly TimeSpan Together = TimeSpan.FromSeconds(3);

    /// <summary>For how long the boat having been at the waypoint counts:
    /// longer than a slow GPS takes between two fixes, short enough that a
    /// step made while the link was down is no news.</summary>
    private static readonly TimeSpan Recent = TimeSpan.FromSeconds(10);

    /// <summary>A leg of a route: which, and the waypoint at its end.</summary>
    internal readonly record struct Leg(string? RouteHref, bool? Reverse, int? Index, double? Latitude, double? Longitude)
    {
        public bool IsKnown => RouteHref is not null && Index is not null && Latitude is not null && Longitude is not null;

        public bool HasSamePoint(in Leg other) =>
            NavigationData.IsSameWaypoint((Latitude, Longitude), (other.Latitude, other.Longitude));
    }

    private Leg _held;

    /// <summary>The leg before the step under way; null while none is.</summary>
    private Leg? _left;
    private DateTime _leftUtc;

    /// <summary>The boat had arrived at the waypoint of <see cref="_left"/>,
    /// and nobody has told yet.</summary>
    private bool _hadArrived;

    /// <summary>When the boat was last at the waypoint of the leg held.</summary>
    private DateTime _atWaypointUtc = DateTime.MinValue;

    /// <summary>Looks at the server's figures for the leg held.</summary>
    /// <param name="distance">Metres to the waypoint.</param>
    /// <param name="crossTrack">Metres beside the leg; null when not
    /// known.</param>
    /// <param name="circle">Radius of the arrival circle in metres; null
    /// without one.</param>
    /// <param name="nowUtc">Now.</param>
    public void NoteDistance(double? distance, double? crossTrack, double? circle, DateTime nowUtc)
    {
        if (IsAtWaypoint(distance, crossTrack, circle)) _atWaypointUtc = nowUtc;
    }

    /// <summary>Whether the boat is at the waypoint or, however far beside the
    /// leg, abeam of it, within the margin of
    /// <see cref="NavigationData.HasLeft"/>. The figures are up to a fix older
    /// than the arrival.</summary>
    internal static bool IsAtWaypoint(double? distance, double? crossTrack, double? circle)
    {
        if (distance is not { } d) return false;
        double beside = crossTrack ?? 0;
        double along = Math.Sqrt(Math.Max(0, d * d - beside * beside));
        return !NavigationData.HasLeft(along, circle ?? 0);
    }

    /// <summary>Takes the leg after its index or its waypoint was
    /// applied.</summary>
    /// <param name="leg">The leg as it is held now.</param>
    /// <param name="isArrivalKnown">The arrival at the waypoint held before is
    /// known already.</param>
    /// <param name="nowUtc">Now.</param>
    /// <param name="left">The leg whose waypoint the boat had reached.</param>
    /// <returns>Whether this completes a step that is an arrival.</returns>
    public bool IsArrivalBehind(in Leg leg, bool isArrivalKnown, DateTime nowUtc, out Leg left)
    {
        left = default;
        var before = _held;
        _held = leg;
        if (leg.Index == before.Index && leg.HasSamePoint(before)) return false;
        // A route that starts comes in halves as well.
        if (!before.IsKnown)
        {
            _left = null;
            return false;
        }
        if (_left is null || !Within(Together, _leftUtc, nowUtc))
        {
            _left = before;
            _leftUtc = nowUtc;
            _hadArrived = !isArrivalKnown && Within(Recent, _atWaypointUtc, nowUtc);
        }
        left = _left.Value;
        if (leg.Index == left.Index || leg.HasSamePoint(left)) return false;
        _left = null;
        _atWaypointUtc = DateTime.MinValue;
        return _hadArrived
            && left.RouteHref == leg.RouteHref && left.Reverse == leg.Reverse
            && leg.Index == left.Index + 1;
    }

    /// <summary>The route has ended.</summary>
    public void Forget()
    {
        _held = default;
        _left = null;
        _atWaypointUtc = DateTime.MinValue;
    }

    /// <summary>False also after the clock was set back.</summary>
    private static bool Within(TimeSpan span, DateTime sinceUtc, DateTime nowUtc) =>
        nowUtc >= sinceUtc && nowUtc - sinceUtc < span;
}
