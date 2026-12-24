using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>Closest approach still ahead, or null: the half of
/// <see cref="Cpa.ComputePassage"/> most CPA tests are about.</summary>
internal static class CpaTestExtensions
{
    extension(Cpa)
    {
        public static Cpa.Passage? Compute(in Cpa.OwnSnapshot own, double lat2, double lon2, double? cog2Rad, double? sog2Ms) =>
            Cpa.ComputePassage(own, lat2, lon2, cog2Rad, sog2Ms) is { TcpaMin: >= 0 } ahead ? ahead : null;

        public static Cpa.Passage? Compute(
            double lat1, double lon1, double? cog1Rad, double? sog1Ms,
            double lat2, double lon2, double? cog2Rad, double? sog2Ms) =>
            Cpa.PrecomputeOwn(lat1, lon1, cog1Rad, sog1Ms) is { } own ? Cpa.Compute(own, lat2, lon2, cog2Rad, sog2Ms) : null;
    }

    extension(Cpa.Passage passage)
    {
        /// <summary>Separation now, by the position the zones judge.</summary>
        public double CurrentDistanceNm =>
            Math.Sqrt(passage.TargetEastM * passage.TargetEastM + passage.TargetNorthM * passage.TargetNorthM) / Format.MetersPerNm;
    }
}
