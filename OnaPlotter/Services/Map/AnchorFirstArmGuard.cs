using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>What happened elsewhere to an anchor whose radius was about to be
/// set.</summary>
public enum AnchorSuperseded { SetElsewhere, RaisedElsewhere, MovedElsewhere, ClearedElsewhere }

/// <summary>
/// Decides whether a first-arm Set-radius panel (opened for an anchor
/// dropped without a radius) may still send its move and radius PUTs.
/// The flow checks it right before each PUT. Signal K has no
/// compare-and-set, so an arm that lands between this check and the PUT
/// still wins server-side; the check closes everything but that window.
/// </summary>
public static class AnchorFirstArmGuard
{
    /// <summary>Pins closer than this are the same drop (GPS jitter).</summary>
    public const double SamePinMeters = 1.0;

    /// <summary>Why the panel no longer arms the anchor it opened for, or
    /// null when it still does. <paramref name="pin"/> is the pin at open
    /// (null skips the pin check); <paramref name="ownMoves"/> is where
    /// moves of ours were sent, which are ours too, whether or not they have
    /// arrived.</summary>
    public static AnchorSuperseded? Superseded(NavigationData data, (double Lat, double Lon)? pin,
        IReadOnlyList<(double Lat, double Lon)> ownMoves)
    {
        if (!data.AnchorActive) return AnchorSuperseded.RaisedElsewhere;
        if (data.AnchorMaxRadius is not null) return AnchorSuperseded.SetElsewhere;
        if (pin is { } p
            && data.AnchorLatitude is double lat && data.AnchorLongitude is double lon
            && !IsAt(p) && !ownMoves.Any(IsAt))
            return AnchorSuperseded.MovedElsewhere;
        return null;

        bool IsAt((double Lat, double Lon) at) =>
            GeoMath.HaversineMeters(at.Lat, at.Lon, lat, lon) <= SamePinMeters;
    }
}
