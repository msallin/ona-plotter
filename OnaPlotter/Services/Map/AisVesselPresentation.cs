using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Pure presentation rules for an AIS / radar target on the chart: name
/// fallbacks, colour roles, label and overlay visibility. Split out of
/// <see cref="AisLayerController"/> so each rule is unit-testable without a
/// store or a clock.
/// </summary>
public static class AisVesselPresentation
{
    private const string BuddyStar = "★ ";

    /// <summary>On-chart label: name, else MMSI, buddy-starred. Null when
    /// the vessel has neither (no label drawn).</summary>
    public static string? DisplayName(string? name, string? mmsi, bool buddy)
    {
        string? baseName = !string.IsNullOrEmpty(name) ? name
            : !string.IsNullOrEmpty(mmsi) ? mmsi
            : null;
        return baseName is null ? null : (buddy ? BuddyStar + baseName : baseName);
    }

    /// <summary>
    /// What a vessel is called wherever the helm reads about it, so that one in
    /// an alarm is found in the list: name, else call sign, else "MMSI &lt;id&gt;"
    /// (the prefix keeps a bare 9-digit number from reading as a distance).
    /// Null when nothing is known, for the caller's own words. The on-chart
    /// label is shorter (<see cref="DisplayName"/>).
    /// </summary>
    public static string? NameOf(string? name, string? callsign, string? mmsi) =>
        !string.IsNullOrWhiteSpace(name) ? name
        : !string.IsNullOrWhiteSpace(callsign) ? callsign
        : !string.IsNullOrWhiteSpace(mmsi) ? "MMSI " + mmsi
        : null;

    /// <summary><see cref="NameOf(string?, string?, string?)"/> of a tracked
    /// target; null also when there is none.</summary>
    public static string? NameOf(AisVessel? v) => v is null ? null : NameOf(v.Name, v.Callsign, v.Mmsi);

    /// <summary>Popup title and CPA chip name, buddy-starred.</summary>
    public static string Title(string? name, string? callsign, string? mmsi, bool buddy)
    {
        string title = NameOf(name, callsign, mmsi) ?? "Unknown";
        return buddy ? BuddyStar + title : title;
    }

    /// <summary>
    /// Popup identity line, parts joined with " · ", the last of them the
    /// <see cref="Dimensions"/>. Null when there is nothing to show.
    /// <para>Example: ("538071935", "V7A6238", "Sailing", 12.5, 4.2) -&gt;
    /// "MMSI 538071935 · Call V7A6238 · Sailing · 12.5 × 4.2 m"</para>
    /// </summary>
    public static string? Subtitle(string? mmsi, string? callsign, string? shipType,
        double? loaM, double? beamM, Unit length)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrEmpty(mmsi)) parts.Add("MMSI " + mmsi);
        if (!string.IsNullOrEmpty(callsign)) parts.Add("Call " + callsign);
        if (!string.IsNullOrEmpty(shipType)) parts.Add(shipType);
        if (Dimensions(loaM, beamM, length) is { } size) parts.Add(size);
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    /// <summary>"12.5 × 4.2 m", or "L 12.5 m" / "B 4.2 m" when AIS static
    /// delivered one of the two; null without a finite one (class B targets
    /// often send neither).</summary>
    public static string? Dimensions(double? loaM, double? beamM, Unit length)
    {
        double? loa = loaM is double l && double.IsFinite(l) ? l : null;
        double? beam = beamM is double b && double.IsFinite(b) ? b : null;
        if (loa is not null && beam is not null) return $"{length.Text(loa)} × {length.Text(beam)} {length.Symbol}";
        if (loa is not null) return $"L {length.Text(loa)} {length.Symbol}";
        return beam is not null ? $"B {length.Text(beam)} {length.Symbol}" : null;
    }

    /// <summary>Marker colour role. Radar targets keep the radar tone
    /// unless in CPA alarm; buddies always win over the alarm (friendly
    /// boats, no red overlay even when close); then alarm; then the
    /// ship-type palette.</summary>
    public static AisTone MarkerTone(bool radar, bool buddy, bool alarm) =>
        radar ? (alarm ? AisTone.Danger : AisTone.Radar)
        : buddy ? AisTone.Buddy
        : alarm ? AisTone.Danger
        : AisTone.Ship;

    /// <summary>COG-vector colour role: the vessel's identity colour,
    /// never the alarm red.</summary>
    public static AisTone VectorTone(bool radar, bool buddy) =>
        radar ? AisTone.Radar : buddy ? AisTone.Buddy : AisTone.Ship;

    /// <summary>
    /// How the name label is drawn. Needs a display name. A distress
    /// beacon (SART, AIS-MOB, EPIRB) is labelled always: its position is
    /// the rescue, so neither harbour mode, the labels-off setting, the
    /// overview zoom nor its age hides it. Any other target's label
    /// yields to that declutter and is hidden past the helm's "AIS
    /// inactive" threshold so a chart full of ghost MMSIs doesn't drown
    /// the live targets, except for a buddy ("where's my friend"
    /// tolerates lateness).
    /// </summary>
    public static AisLabel Label(bool hasName, double ageSeconds,
        double inactiveSeconds, bool beacon, bool buddy) =>
        !hasName ? AisLabel.Hidden
        : beacon ? AisLabel.Always
        : ageSeconds < inactiveSeconds || buddy ? AisLabel.Declutter
        : AisLabel.Hidden;

    /// <summary>
    /// Closing-encounter overlay. Drawn only for a closing target
    /// (TCPA &gt; 0) with a projected CPA point, red for the alarm band,
    /// amber for the warning band.
    /// </summary>
    public static AisCpaOverlay CpaOverlay(Cpa.Threat threat, double? tcpaMin, bool hasCpaPoint)
    {
        if (tcpaMin is not > 0 || !hasCpaPoint) return AisCpaOverlay.None;
        return threat switch
        {
            Cpa.Threat.Alarm => AisCpaOverlay.Alarm,
            Cpa.Threat.Warn => AisCpaOverlay.Warn,
            Cpa.Threat.None => AisCpaOverlay.None,
        };
    }

    /// <summary>Chevron rotation: COG, else heading. SART beacons are
    /// not rotated, nor a target whose angle is not a finite number.</summary>
    public static double? RotationRad(bool sart, double? cogRad, double? headingRad) =>
        sart ? null : (cogRad ?? headingRad) is double r && double.IsFinite(r) ? r : null;

    /// <summary>Rounds for display precision, null-propagating.</summary>
    public static double? Round(double? v, int decimals) =>
        v is double d && double.IsFinite(d)
            ? Math.Round(d, decimals, MidpointRounding.AwayFromZero)
            : null;

    /// <summary>True when the target is a radar ARPA track.</summary>
    public static bool IsRadar(AisVessel v) => v.Source == TargetSource.Radar;
}
