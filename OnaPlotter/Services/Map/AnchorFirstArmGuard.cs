using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Decides whether a first-arm Set-radius panel (opened for an anchor
/// dropped without a radius) may still send its move and radius PUTs.
/// The page checks it right before each PUT. Signal K has no
/// compare-and-set, so an arm that lands between this check and the PUT
/// still wins server-side; the check closes everything but that window.
/// </summary>
public static class AnchorFirstArmGuard
{
    public const string SetElsewhere = "Alarm radius was set elsewhere - panel closed";
    public const string RaisedElsewhere = "Anchor was raised elsewhere - panel closed";
    public const string MovedElsewhere = "Anchor was moved elsewhere - panel closed";

    /// <summary>Pins closer than this are the same drop (GPS jitter).</summary>
    public const double SamePinMeters = 1.0;

    /// <summary>Why the panel no longer arms the anchor it opened for, or
    /// null when it still does. <paramref name="pin"/> is the pin at open
    /// (null skips the pin check); <paramref name="checkPin"/> is off
    /// after our own move, whose new position may not have echoed back.</summary>
    public static string? Superseded(NavigationData data, (double Lat, double Lon)? pin, bool checkPin)
    {
        if (!data.AnchorActive) return RaisedElsewhere;
        if (data.AnchorMaxRadius is not null) return SetElsewhere;
        if (checkPin && pin is { } p
            && data.AnchorLatitude is double lat && data.AnchorLongitude is double lon
            && GeoMath.HaversineMeters(p.Lat, p.Lon, lat, lon) > SamePinMeters)
            return MovedElsewhere;
        return null;
    }
}
