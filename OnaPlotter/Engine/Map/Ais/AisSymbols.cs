using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Ais;

/// <summary>
/// What an AIS marker looks like on screen, in one place for the label
/// source and the sprites that draw the markers: the icon sizes and the
/// CPA-alarm pulse ring.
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

    /// <summary>The CPA-alarm pulse ring at rest: its diameter at the
    /// centre of its border.</summary>
    public const float RingDiameterPx = 12;

    /// <summary>The width of the pulse ring's border at rest.</summary>
    public const float RingBorderPx = 2;

    /// <summary>The scale the pulse ring grows to.</summary>
    public const double RingMaxScale = 3.2;

    /// <summary>Outer size of the pulse ring at its widest, 44.8 px: the
    /// room labels leave it.</summary>
    public const float PulseRingPx = (float)((RingDiameterPx + RingBorderPx) * RingMaxScale);

    /// <summary>The marker icon's size: the bullseye for a distress beacon
    /// (<see cref="AisVesselStatic.Beacon"/>), the triangle for a radar
    /// target, else the chevron.</summary>
    public static float IconPx(AisVesselStatic identity) =>
        identity.IsBeacon ? BeaconIconPx : identity.Radar ? RadarIconPx : AisIconPx;

    /// <summary>The square the marker covers: its icon, or the pulse ring
    /// when the target pulses and the ring is the larger.</summary>
    public static float SymbolPx(AisVesselStatic identity, bool pulse) =>
        pulse ? Math.Max(IconPx(identity), PulseRingPx) : IconPx(identity);
}
