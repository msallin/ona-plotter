using OnaPlotter.Utilities;

namespace OnaPlotter.Models;

/// <summary>
/// Finds the arrival behind a waypoint that the server moved the route on
/// from. A server that does so sends no arrival notification there: only the
/// next leg, and until then the boat's distance to the waypoint. An arrival is
/// a step to the following waypoint of the same route, in the same direction,
/// with the boat at the waypoint left. A step of the helm's from further away
/// is none.
/// <para>Each course path comes as a message of its own, and none names its
/// waypoint. Which one it belongs to:</para>
/// <list type="bullet">
/// <item>An index goes with the next point that follows it: the server sends
/// the two in this order, whoever moves the route on, and an edited waypoint
/// with the index unchanged. If none follows, it goes with the one that came
/// just before.</item>
/// <item>A distance belongs to the waypoint that the boat's own position is as
/// far from. The server sends the last one of a leg before the step and the
/// first of the next after it. While a client's send buffer is full it keeps
/// only the newest value of each path, whatever the subscription's policy, and
/// then sends them by source, in the order the paths first came: a distance can
/// then come on either side of a step. Its cross-track error comes just before
/// it, of the same fix.</item>
/// </list>
/// <para>Undecided without an own position: a distance that comes before the
/// step is known to be complete. It then counts for either waypoint, as an
/// arrival told too much is better than one missed.</para>
/// <para>For the same reason a distance after both halves of a step still counts
/// for the waypoint left where it fits. The price: a step by hand on a bend, with
/// the boat about as far from the one waypoint as from the next and abeam of the
/// next, is told as an arrival. The route is not touched by it.</para>
/// </summary>
internal sealed class RouteStepWatch
{
    /// <summary>What belongs to one step comes within this time.</summary>
    private static readonly TimeSpan Together = TimeSpan.FromSeconds(3);

    /// <summary>For how long the boat having been at the waypoint counts:
    /// longer than a slow GPS takes between two fixes, short enough that a
    /// step made while the link was down is no news.</summary>
    private static readonly TimeSpan Recent = TimeSpan.FromSeconds(10);

    /// <summary>How far, in metres, the server's distance may be off the own
    /// one to the same waypoint: a fast boat between two fixes, two GPS
    /// antennas.</summary>
    private const double SameDistance = 50;

    /// <summary>The same as a part of the distance: the server may calculate a
    /// rhumb line.</summary>
    private const double SameDistancePart = 0.01;

    /// <summary>Where the boat is.</summary>
    /// <param name="Latitude">Own position; null while there is no live
    /// one.</param>
    /// <param name="Longitude">As <paramref name="Latitude"/>.</param>
    /// <param name="Circle">Radius of the arrival circle in metres; null
    /// without one.</param>
    /// <param name="Distance">The server's metres to a waypoint; null when there
    /// is no new one.</param>
    /// <param name="CrossTrack">The server's metres beside the leg, of the same
    /// fix; null when not known.</param>
    internal readonly record struct Sighting(double? Latitude, double? Longitude, double? Circle,
        double? Distance = null, double? CrossTrack = null);

    /// <summary>A waypoint reached, and its index in the route.</summary>
    internal readonly record struct Reached(double Latitude, double Longitude, int Index);

    private readonly record struct Waypoint(double Latitude, double Longitude, DateTime BoatThereUtc)
    {
        public Waypoint SeenFrom(in Sighting boat, DateTime nowUtc) =>
            IsAt(this, boat) ? this with { BoatThereUtc = nowUtc } : this;
    }

    /// <summary>The next point before the last one.</summary>
    /// <param name="Point">The waypoint.</param>
    /// <param name="IsTold">The arrival there is known already.</param>
    /// <param name="Utc">When it was left.</param>
    /// <param name="HasStep">Its index step came first, so no later one is
    /// its own.</param>
    private readonly record struct LeftPoint(Waypoint Point, bool IsTold, DateTime Utc, bool HasStep);

    /// <summary>The last change of the index.</summary>
    /// <param name="From">Null when a route started.</param>
    /// <param name="To">Null when the server no longer tells it.</param>
    /// <param name="IsSameRoute">The same route in the same direction.</param>
    /// <param name="Utc">When it came.</param>
    /// <param name="HasPoint">Its next point came after it.</param>
    private readonly record struct IndexStep(int? From, int? To, bool IsSameRoute, DateTime Utc, bool HasPoint);

    private (string? Href, bool? Reverse) _route;
    private int? _index;
    private Waypoint? _next;
    private LeftPoint? _left;
    private IndexStep? _step;

    /// <summary>Takes a distance of the server's.</summary>
    /// <returns>The waypoint whose arrival this completes, or null.</returns>
    public Reached? NoteDistance(in Sighting boat, DateTime nowUtc)
    {
        if (_next is { } next) _next = next.SeenFrom(boat, nowUtc);
        // Without an own position, one that follows index and point is taken for
        // the next waypoint's: it is after every step, and counting it for the
        // point left would tell an arrival for each step by hand close to the
        // next waypoint. The other way round takes an edit and a step in one
        // full send buffer.
        if (_left is { } left && (boat.Latitude is not null || !left.HasStep))
            _left = left with { Point = left.Point.SeenFrom(boat, nowUtc) };
        return Complete(nowUtc);
    }

    /// <summary>Takes the index of the next point, after the route it counts
    /// in.</summary>
    /// <returns>The waypoint whose arrival this completes, or null.</returns>
    public Reached? NoteIndex(string? routeHref, bool? reverse, int? index, DateTime nowUtc)
    {
        var route = (routeHref, reverse);
        bool isSameRoute = route == _route && routeHref is not null;
        if (isSameRoute && index == _index) return null;
        // A route that starts after its next point was told awaits no other.
        _step = new(_index, index, isSameRoute, nowUtc, HasPoint: _index is null && _next is not null);
        _route = route;
        _index = index;
        if (_left is { HasStep: true }) _left = null;
        return Complete(nowUtc);
    }

    /// <summary>Takes the position of the next point.</summary>
    /// <param name="latitude">Degrees.</param>
    /// <param name="longitude">Degrees.</param>
    /// <param name="isTold">The arrival at the one held before is known
    /// already.</param>
    /// <param name="boat">Without a distance: those that came were of the
    /// waypoint before.</param>
    /// <param name="nowUtc">Now.</param>
    /// <returns>The waypoint whose arrival this completes, or null.</returns>
    public Reached? NotePoint(double latitude, double longitude, bool isTold, in Sighting boat, DateTime nowUtc)
    {
        if (_next is { } held
            && NavigationData.IsSameWaypoint((held.Latitude, held.Longitude), (latitude, longitude))) return null;
        bool hasStep = IsStepAhead(nowUtc);
        _left = _next is { } left ? new(left.SeenFrom(boat, nowUtc), isTold, nowUtc, hasStep) : null;
        // A step that has its point, or is long past, is not this one's.
        _step = hasStep ? _step!.Value with { HasPoint = true } : null;
        _next = new(latitude, longitude, DateTime.MinValue);
        return Complete(nowUtc);
    }

    /// <summary>The index of the next point held; null while it is not known: no
    /// route, or a point that came just now ahead of any index. The index held is
    /// then that of the waypoint before, unless it was an edit. An index that
    /// comes much later is not waited for: no server sends it so, and after an
    /// edit it is that of the next leg.</summary>
    public int? IndexOfPoint(DateTime nowUtc)
    {
        if (_left is { HasStep: false } left && Within(Together, left.Utc, nowUtc)) return null;
        return IsStepAhead(nowUtc) ? _step!.Value.From : _index;
    }

    /// <summary>Another route, or the other direction: what is known of a step is
    /// of the course before.</summary>
    public void ForgetStep()
    {
        _left = null;
        _step = null;
    }

    /// <summary>The route has ended.</summary>
    public void Forget()
    {
        _route = default;
        _index = null;
        _next = null;
        _left = null;
        _step = null;
    }

    /// <summary>The index has changed and its next point has not come.</summary>
    private bool IsStepAhead(DateTime nowUtc) =>
        _step is { HasPoint: false } step && Within(Together, step.Utc, nowUtc);

    /// <summary>The waypoint left, if the boat was there and the index has
    /// stepped on from it. It is told once.</summary>
    private Reached? Complete(DateTime nowUtc)
    {
        if (_step is not { IsSameRoute: true, From: { } from } step || step.To != from + 1
            || !Within(Together, step.Utc, nowUtc)
            || _left is not { IsTold: false } left || !Within(Together, left.Utc, nowUtc)
            || !Within(Recent, left.Point.BoatThereUtc, nowUtc)) return null;
        _left = null;
        _step = null;
        return new(left.Point.Latitude, left.Point.Longitude, from);
    }

    private static bool IsAt(in Waypoint point, in Sighting boat)
    {
        if (boat is { Latitude: { } lat, Longitude: { } lon })
        {
            double own = GeoMath.HaversineMeters(lat, lon, point.Latitude, point.Longitude);
            if (!NavigationData.HasLeft(own, boat.Circle ?? 0)) return true;
            if (boat.Distance is not { } told
                || Math.Abs(told - own) > Math.Max(SameDistance, own * SameDistancePart)) return false;
        }
        return IsAtWaypoint(boat.Distance, boat.CrossTrack, boat.Circle);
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

    /// <summary>False also after the clock was set back.</summary>
    private static bool Within(TimeSpan span, DateTime sinceUtc, DateTime nowUtc) =>
        nowUtc >= sinceUtc && nowUtc - sinceUtc < span;
}
