using OnaPlotter.Engine.Render;

namespace OnaPlotter.Utilities;

/// <summary>
/// One AIS push to <see cref="OnaPlotter.Engine.Facades.IAisLayer.UpdateAisTargets"/>. A full snapshot
/// (<see cref="BaseSeq"/> = -1) replaces the renderer's state; a delta
/// carries only vessels whose rendered state changed since
/// <see cref="BaseSeq"/>, plus the contexts that left the chart. The
/// renderer refuses a delta whose base it doesn't hold (map re-init,
/// deferred update) and <c>AisLayerController</c> answers with a
/// full snapshot. A vessel the renderer does not hold yet comes with its
/// <see cref="AisVesselUpdate.Static"/>, and a context is listed once.
/// </summary>
/// <param name="Seq">Sequence number of this push.</param>
/// <param name="BaseSeq">Sequence the delta applies on top of; -1 for a
/// full snapshot.</param>
/// <param name="Vessels">New or changed vessels.</param>
/// <param name="Removed">Contexts to drop from the chart.</param>
public sealed record AisUpdatePayload(
    int Seq,
    int BaseSeq,
    AisVesselUpdate[] Vessels,
    string[] Removed)
{
    /// <summary><see cref="BaseSeq"/> value marking a full snapshot.</summary>
    public const int FullSnapshot = -1;

    /// <summary>True when this push replaces the renderer's state.</summary>
    public bool IsFull => BaseSeq == FullSnapshot;
}

/// <summary>Theme colour role for a marker or COG vector. The renderer
/// maps roles to the live <c>--map-*</c> palette (so night mode
/// re-themes them); <see cref="Ship"/> uses the vessel's
/// <see cref="AisVesselStatic.ShipColor"/>.</summary>
public enum AisTone
{
    Ship,
    Buddy,
    Danger,
    Radar,
}

/// <summary>Closing-encounter overlay for a target: red with a pinned
/// chip for <see cref="Alarm"/>, amber with a chip on hover / tap for
/// <see cref="Warn"/>.</summary>
public enum AisCpaOverlay
{
    None,
    Alarm,
    Warn,
}

/// <summary>How a target's name label is drawn. <see cref="Declutter"/>
/// yields to the chart's declutter (harbour mode, the labels-off
/// setting, the overview zoom), which the renderer holds;
/// <see cref="Always"/> stays through all of it.</summary>
public enum AisLabel
{
    Hidden,
    Declutter,
    Always,
}

/// <summary>
/// Identity fields that change only when AIS static data, the buddy list
/// or the target source changes. Sent with a vessel on a full snapshot
/// and whenever it differs from what the renderer holds; otherwise
/// omitted so a 200-vessel harbour doesn't resend names every tick.
/// </summary>
public sealed record AisVesselStatic
{
    public string? Name { get; init; }

    public string? Mmsi { get; init; }

    public bool Buddy { get; init; }

    /// <summary>Radar ARPA target: outline-triangle icon, no buddy
    /// affordance.</summary>
    public bool Radar { get; init; }

    /// <summary>The distress beacon it is (<see cref="AisSart"/>), or
    /// <see cref="BeaconKind.None"/> for a vessel.</summary>
    public BeaconKind Beacon { get; init; }

    /// <summary>A distress beacon: drawn as its bullseye, labelled
    /// always.</summary>
    public bool IsBeacon => Beacon != BeaconKind.None;

    /// <summary>The glyph drawn inside the chevron
    /// (<see cref="AisPalette.ShipTypeCategory"/>).</summary>
    public ShipCategory GlyphCategory { get; init; }

    /// <summary>Ship-type palette colour for <see cref="AisTone.Ship"/>.</summary>
    public Rgba ShipColor { get; init; } = AisPalette.Default;

    /// <summary>On-chart label (name, else MMSI, buddy-starred), or null
    /// when the vessel has neither.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Popup title and CPA chip name.</summary>
    public string Title { get; init; } = "";

    /// <summary>Popup identity line: "MMSI 538071935 · Call V7A6238 ·
    /// Sailing · 12.5 × 4.2 m", or null when nothing is known.</summary>
    public string? Subtitle { get; init; }
}

/// <summary>
/// One vessel of an <see cref="AisUpdatePayload"/>: its dynamic state, whole,
/// and what changed of its identity and trail. The renderer applies the
/// latter and keeps only the results, so the trail arrays live for one push.
/// Trail points are finite.
/// </summary>
public readonly record struct AisVesselUpdate
{
    /// <summary>The vessel's dynamic state.</summary>
    public required AisVesselPayload Payload { get; init; }

    /// <summary>Identity fields when they changed (or on a full
    /// snapshot); null means "keep what you have".</summary>
    public AisVesselStatic? Static { get; init; }

    /// <summary>Whole trail as flat <c>[lat0, lon0, ...]</c>, replacing
    /// the renderer's copy. Set on a full snapshot and for a vessel new to
    /// the renderer.</summary>
    public double[]? Trail { get; init; }

    /// <summary>Points to append to the renderer's trail after
    /// <see cref="TrailTrim"/>.</summary>
    public double[]? TrailAppend { get; init; }

    /// <summary>Points to drop from the head of the renderer's trail
    /// (clamped to what it holds).</summary>
    public int TrailTrim { get; init; }
}

/// <summary>
/// Rendered state of one vessel. Every presentation decision (tone,
/// opacity, label visibility, CPA overlay, popup numbers) is resolved
/// here, so the chart only applies values. The record is the
/// complete dynamic state: a null field means "absent" (e.g. no COG
/// vector), not "unchanged". What travels as a change, identity and
/// trail, is on <see cref="AisVesselUpdate"/>.
/// <para>Every number is finite and every point has both coordinates or
/// neither: <c>AisLayerController</c> leaves out a target whose Signal K
/// position, COG or SOG is not a finite number, and a derived point that
/// is not.</para>
/// </summary>
public sealed record AisVesselPayload
{
    public string Context { get; init; } = "";

    public double Lat { get; init; }
    public double Lon { get; init; }

    /// <summary>Chevron rotation (COG, else heading), null for SART
    /// beacons and targets with neither.</summary>
    public double? RotationRad { get; init; }

    public AisTone MarkerTone { get; init; }

    /// <summary>COG vector colour role. Keeps the vessel's identity
    /// colour when the CPA alarm turns the marker red: the vector says
    /// where it's heading, the marker carries the alarm.</summary>
    public AisTone VectorTone { get; init; }

    /// <summary>CPA-alarm pulse ring around the marker.</summary>
    public bool Pulse { get; init; }

    /// <summary>Marker opacity 0..1 from <see cref="StalenessOpacity"/>;
    /// 1 for fresh targets, SART beacons and buddies.</summary>
    public double Opacity { get; init; } = 1;

    /// <summary>Name label.</summary>
    public AisLabel Label { get; init; }

    /// <summary>COG-vector endpoint, null when stationary or COG / SOG
    /// unknown.</summary>
    public double? VectorEndLat { get; init; }
    public double? VectorEndLon { get; init; }

    /// <summary>The threat band as <c>AisLayerController</c> decided it:
    /// the local classification combined with a server plugin's alarm and
    /// capped by a snooze. It can be <see cref="Cpa.Threat.Alarm"/> with no
    /// <see cref="CpaOverlay"/> drawn, for example a plugin alarm while the
    /// own fix is lost, so label priority follows the band, not the
    /// overlay.</summary>
    public Cpa.Threat CpaThreat { get; init; }

    public AisCpaOverlay CpaOverlay { get; init; }

    /// <summary>CPA and TCPA (min, whole), present only for a closing target
    /// (TCPA &gt; 0).</summary>
    public Figure? Cpa { get; init; }
    public double? TcpaMin { get; init; }

    /// <summary>Target's projected position at TCPA, present whenever
    /// <see cref="CpaOverlay"/> is not None.</summary>
    public double? CpaPointLat { get; init; }
    public double? CpaPointLon { get; init; }

    /// <summary>Own ship's projected position at the same TCPA; null
    /// without an own fix (overlay degrades to target side only).</summary>
    public double? OwnCpaPointLat { get; init; }
    public double? OwnCpaPointLon { get; init; }

    public string? ColregsLabel { get; init; }
    public string? ColregsRole { get; init; }
    /// <summary>Own ship is the give-way vessel.</summary>
    public bool ColregsGiveWay { get; init; }

    /// <summary>Popup offers "Snooze alarm" (threatening, not a buddy,
    /// not already snoozed, no emergency).</summary>
    public bool Snoozable { get; init; }

    /// <summary>End of the helm's snooze on this boat, UTC in whole seconds;
    /// the popup shows "Snoozed until hh:mm" with Unsnooze. Null when not
    /// snoozed.</summary>
    public DateTime? SnoozedUntil { get; init; }

    /// <summary>Speed over ground. The popup's values are as printed, so an
    /// unchanged reading doesn't count as a change.</summary>
    public Figure? Sog { get; init; }
    /// <summary>COG and heading as printed, in the helm's course
    /// reference with its T / M (<see cref="Directions"/>),
    /// e.g. <c>"212°M"</c>; <c>"--°"</c> when not reported.</summary>
    public string CogText { get; init; } = "--°";
    public string HeadingText { get; init; } = "--°";
    /// <summary>Range from own ship; null without an own fix.</summary>
    public Figure? Range { get; init; }
    /// <summary>Bearing from own ship as printed, like
    /// <see cref="CogText"/>; null without an own fix.</summary>
    public string? BearingText { get; init; }

    /// <summary>Most recent AIS evidence, UTC in whole seconds, so a report
    /// within the same second is no change; null for none.</summary>
    public DateTime? LastAisSeen { get; init; }
}
