using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>The encounter of two power-driven vessels, which the geometry
/// tests are about.</summary>
internal static class ColregsTestExtensions
{
    extension(Colregs)
    {
        public static Colregs.Result Classify(
            double ownLat, double ownLon, double ownCogRad, double ownSogMs,
            double tgtLat, double tgtLon, double tgtCogRad, double tgtSogMs) =>
            Colregs.Classify(ownLat, ownLon, ownCogRad, ownSogMs, tgtLat, tgtLon, tgtCogRad, tgtSogMs,
                Colregs.VesselType.Power, Colregs.VesselType.Power, Colregs.TargetStatus.Ordinary,
                Colregs.Category.Indeterminate);
    }
}
