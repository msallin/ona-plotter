namespace OnaPlotter.Models;

/// <summary>The boat reached a waypoint, as the server says. A new instance
/// per arrival: compare by reference to tell one from the next.</summary>
/// <param name="latitude">The waypoint's latitude, degrees.</param>
/// <param name="longitude">The waypoint's longitude, degrees.</param>
/// <param name="atUtc">When this plotter learned of it, client clock.</param>
/// <param name="pointIndex">See <see cref="PointIndex"/>.</param>
public sealed class CourseArrival(double latitude, double longitude, DateTime atUtc, int? pointIndex)
{
    public double Latitude { get; } = latitude;
    public double Longitude { get; } = longitude;
    public DateTime AtUtc { get; } = atUtc;

    /// <summary>The waypoint's index in the active route, in the direction of
    /// travel; null when there was no route or it was not told yet: the index
    /// held by the time anyone looks is then this waypoint's, if it still is the
    /// next one. Otherwise the course may be on another leg by then, or with only
    /// one half of it.</summary>
    public int? PointIndex { get; } = pointIndex;
}
