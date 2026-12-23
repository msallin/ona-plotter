namespace OnaPlotter.Models;

/// <summary>The boat reached a waypoint, as the server says. A new instance
/// per arrival: compare by reference to tell one from the next.</summary>
/// <param name="Latitude">The waypoint's latitude, degrees.</param>
/// <param name="Longitude">The waypoint's longitude, degrees.</param>
/// <param name="AtUtc">When this plotter learned of it, client clock.</param>
public sealed class CourseArrival(double latitude, double longitude, DateTime atUtc)
{
    public double Latitude { get; } = latitude;
    public double Longitude { get; } = longitude;
    public DateTime AtUtc { get; } = atUtc;
}
