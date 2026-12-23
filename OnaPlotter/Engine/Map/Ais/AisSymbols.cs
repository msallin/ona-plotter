using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Ais;

/// <summary>
/// What an AIS marker looks like on screen, in one place for the label
/// source and the sprites that draw the markers: the icon sizes of
/// <c>aisLayer.js</c>, the CPA-alarm pulse ring, and which targets are
/// distress beacons.
/// </summary>
public static class AisSymbols
{
    /// <summary>Chevron of an AIS target (<c>AIS_ICON_SIZE</c>): a little
    /// under the own boat's 30 px so the own boat stays the biggest.</summary>
    public const float AisIconPx = 28;

    /// <summary>Outline triangle of a radar ARPA target (<c>RADAR_ICON_SIZE</c>).</summary>
    public const float RadarIconPx = 26;

    /// <summary>Bullseye of a SART, MOB or EPIRB beacon (the 44 px
    /// <c>sart-icon</c>), unlike a vessel on purpose.</summary>
    public const float BeaconIconPx = 44;

    /// <summary>Outer size of the CPA-alarm pulse ring at its widest: a
    /// 10 px ring with a 2 px border (14 px), scaled to 3.2 by the
    /// <c>cpa-danger-pulse</c> animation (app.css), so 44.8 px.</summary>
    public const float PulseRingPx = 14 * 3.2f;

    /// <summary>
    /// A SART, MOB or EPIRB beacon: the controller's own classification
    /// (<see cref="AisSart"/>, the one that also sets
    /// <see cref="AisVesselStatic.SartCategory"/> and raises the SART
    /// alarm) applied to the vessel's MMSI and context. Its name passes
    /// every chart-wide label gate and ranks Danger. The one beacon test
    /// of the GL AIS layer; it allocates only for a context with a 9xx
    /// MMSI and no MMSI field, so callers cache it per identity.
    /// </summary>
    public static bool IsBeacon(AisVesselStatic identity, string context) =>
        AisSart.IsDistressBeacon(identity.Mmsi, context);

    /// <summary><see cref="IsBeacon(AisVesselStatic, string)"/>, with the
    /// beacon's category ("SART", "MOB", "EPIRB"; null for a vessel that is
    /// not one, or a beacon whose category the test does not give) from the
    /// same classification, worked out once.</summary>
    public static bool IsBeacon(AisVesselStatic identity, string context, out string? category)
    {
        category = AisSart.CategoryFromAny(identity.Mmsi, context);
        return category is not null;
    }

    /// <summary>The marker icon's size: the bullseye for a beacon, the
    /// triangle for a radar target, else the chevron.</summary>
    public static float IconPx(AisVesselStatic identity, bool beacon) =>
        beacon ? BeaconIconPx : identity.Radar ? RadarIconPx : AisIconPx;

    /// <summary>The square the marker covers: its icon, or the pulse ring
    /// when the target pulses and the ring is the larger.</summary>
    public static float SymbolPx(AisVesselStatic identity, bool beacon, bool pulse) =>
        pulse ? Math.Max(IconPx(identity, beacon), PulseRingPx) : IconPx(identity, beacon);

    /// <summary>What a nameless beacon reads as: its category as the helm
    /// knows it ("SART", "AIS-MOB", "EPIRB"), or the category as given for
    /// one this list does not know.</summary>
    public static string BeaconText(string category) => category switch
    {
        "SART" => "SART",
        "MOB" => "AIS-MOB",
        "EPIRB" => "EPIRB",
        _ => category,
    };
}
