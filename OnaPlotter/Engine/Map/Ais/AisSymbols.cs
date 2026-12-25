using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Ais;

/// <summary>
/// What an AIS marker looks like on screen, in one place for the label
/// source and the sprites that draw the markers: the icon sizes, the
/// CPA-alarm pulse ring, and what a beacon reads as.
/// </summary>
public static class AisSymbols
{
    /// <summary>Chevron of an AIS target (<c>AIS_ICON_SIZE</c>): a little
    /// under the own boat's 30 px so the own boat stays the biggest.</summary>
    public const float AisIconPx = 28;

    /// <summary>Outline triangle of a radar ARPA target (<c>RADAR_ICON_SIZE</c>).</summary>
    public const float RadarIconPx = 26;

    /// <summary>Bullseye of a SART, MOB or EPIRB beacon, unlike a vessel on
    /// purpose.</summary>
    public const float BeaconIconPx = 44;

    /// <summary>Outer size of the CPA-alarm pulse ring at its widest: a
    /// 10 px ring with a 2 px border (14 px), scaled to 3.2 at
    /// the end of the pulse, so 44.8 px.</summary>
    public const float PulseRingPx = 14 * 3.2f;

    /// <summary>The marker icon's size: the bullseye for a distress beacon
    /// (<see cref="AisVesselStatic.Beacon"/>), the triangle for a radar
    /// target, else the chevron.</summary>
    public static float IconPx(AisVesselStatic identity) =>
        identity.IsBeacon ? BeaconIconPx : identity.Radar ? RadarIconPx : AisIconPx;

    /// <summary>The square the marker covers: its icon, or the pulse ring
    /// when the target pulses and the ring is the larger.</summary>
    public static float SymbolPx(AisVesselStatic identity, bool pulse) =>
        pulse ? Math.Max(IconPx(identity), PulseRingPx) : IconPx(identity);

    /// <summary>What a nameless beacon reads as: its kind as the helm knows
    /// it ("SART", "AIS-MOB", "EPIRB").</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is
    /// <see cref="BeaconKind.None"/>.</exception>
    public static string BeaconText(BeaconKind kind) => kind == BeaconKind.Mob ? "AIS-MOB" : AisSart.Name(kind);
}
