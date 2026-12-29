namespace OnaPlotter.Utilities;

/// <summary>
/// When an anchor pin and an alarm radius count as the ones known already.
/// The ANCHOR NOT ARMED clock, the peak distance, the radius panel and the
/// check before a Set all go by it: with limits of their own, one would take
/// for a new anchor what another takes for the old one.
/// </summary>
public static class AnchorIdentity
{
    private const double SamePinMeters = 1.0;
    private const double SameRadiusMeters = 0.5;

    /// <summary>Whether two pins are of the same drop. They are up to 1 m
    /// apart, the jitter of one fix; an anchor laid anew lies farther
    /// off.</summary>
    public static bool IsSamePin(double lat1, double lon1, double lat2, double lon2) =>
        GeoMath.HaversineMeters(lat1, lon1, lat2, lon2) <= SamePinMeters;

    /// <summary>Whether a radius is the one that was sent, or was known: less
    /// than 0.5 m apart, as a server may round it.</summary>
    public static bool IsSameRadius(double a, double b) => Math.Abs(a - b) < SameRadiusMeters;
}
