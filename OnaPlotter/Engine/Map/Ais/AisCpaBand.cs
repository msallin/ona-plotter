using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Ais;

/// <summary>
/// A target's CPA threat band as <see cref="AisLayerController"/> decided
/// it (<see cref="AisVesselPayload.CpaThreat"/>: the local classification
/// combined with a server plugin's alarm and capped by a snooze). It can
/// be <see cref="Alarm"/> with no <see cref="AisCpaOverlay"/> drawn, for
/// example a plugin alarm while the own fix is lost, so label priority
/// follows the band, not the overlay.
/// When adding a band: add its wire text in
/// <see cref="AisCpaBandWire.TryParse"/> (the
/// controller's <c>ThreatToWireString</c>) and its label priority in
/// <see cref="AisLabelCandidates"/>.
/// </summary>
public enum AisCpaBand : byte
{
    None = 0,
    Warn = 1,
    Alarm = 2,
}

/// <summary>Wire text of <see cref="AisCpaBand"/>.</summary>
public static class AisCpaBandWire
{
    /// <summary>The band for its wire text: "none", "warn" or "alarm".</summary>
    /// <returns>False for any other text.</returns>
    public static bool TryParse(string? text, out AisCpaBand band)
    {
        switch (text)
        {
            case "none": band = AisCpaBand.None; return true;
            case "warn": band = AisCpaBand.Warn; return true;
            case "alarm": band = AisCpaBand.Alarm; return true;
            default: band = AisCpaBand.None; return false;
        }
    }
}
