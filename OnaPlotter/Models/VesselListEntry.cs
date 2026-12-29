namespace OnaPlotter.Models;

/// <summary>
/// Snapshot of an AIS vessel plus ownship-relative figures: a row of the
/// Layers panel's list (<see cref="OnaPlotter.Services.Map.VesselListBuilder"/>).
/// </summary>
public sealed record VesselListEntry(
    string Context,
    string DisplayName,
    string? Mmsi,
    double? CpaNm,
    double? TcpaMin,
    double? DistanceNm,
    /// <summary>Bearing from own ship in the helm's course reference
    /// (<see cref="NavigationData.ShowTrue"/>); null without a live
    /// own fix.</summary>
    DirectionReading? Bearing,
    double? SogKn,
    bool IsBuddy,
    string? ColregsLabel,
    OnaPlotter.Utilities.Colregs.Role ColregsRole,
    /// <summary>LOA in metres from <c>design.length.overall</c> (AIS
    /// Type 5 / 24 static). Null when the AIS source hasn't broadcast
    /// static - common for class-B targets. Layers-panel row hides
    /// the dimensions chip entirely when both this and
    /// <see cref="BeamMeters"/> are null.</summary>
    double? LengthOverallMeters = null,
    /// <summary>Beam in metres from <c>design.beam</c>. Same null
    /// semantics as <see cref="LengthOverallMeters"/>.</summary>
    double? BeamMeters = null,
    /// <summary>CPA threat band, the chart chip's: drives the row's
    /// warning / danger colour.</summary>
    OnaPlotter.Utilities.Cpa.Threat Threat = OnaPlotter.Utilities.Cpa.Threat.None);
