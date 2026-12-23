using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>What happened elsewhere to an anchor that a first-arm panel was
/// about to arm.</summary>
public enum AnchorSuperseded { SetElsewhere, RaisedElsewhere, MovedElsewhere }

/// <summary>
/// Decides whether a first-arm Set-radius panel (opened for an anchor
/// dropped without a radius) may still send its move and radius PUTs.
/// The page checks it right before each PUT. Signal K has no
/// compare-and-set, so an arm that lands between this check and the PUT
/// still wins server-side; the check closes everything but that window.
/// </summary>
public static class AnchorFirstArmGuard
{
    /// <summary>Pins closer than this are the same drop (GPS jitter).</summary>
    public const double SamePinMeters = 1.0;

    /// <summary>Why the panel no longer arms the anchor it opened for, or
    /// null when it still does. <paramref name="pin"/> is the pin at open
    /// (null skips the pin check); <paramref name="checkPin"/> is off
    /// after our own move, whose new position may not have echoed back;
    /// <paramref name="unansweredMove"/> is where a move of ours without an
    /// answer was sent, a second pin that is ours.</summary>
    public static AnchorSuperseded? Superseded(NavigationData data, (double Lat, double Lon)? pin, bool checkPin,
        (double Lat, double Lon)? unansweredMove = null)
    {
        if (!data.AnchorActive) return AnchorSuperseded.RaisedElsewhere;
        if (data.AnchorMaxRadius is not null) return AnchorSuperseded.SetElsewhere;
        if (checkPin && pin is { } p
            && data.AnchorLatitude is double lat && data.AnchorLongitude is double lon
            && !IsAt(p) && !(unansweredMove is { } sent && IsAt(sent)))
            return AnchorSuperseded.MovedElsewhere;
        return null;

        bool IsAt((double Lat, double Lon) at) =>
            GeoMath.HaversineMeters(at.Lat, at.Lon, lat, lon) <= SamePinMeters;
    }
}
