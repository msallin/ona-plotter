using OnaPlotter.Utilities;

namespace OnaPlotter.Services;

/// <summary>How close the boat sails to her polar speed.</summary>
public enum PolarBand
{
    /// <summary>95 % of the target or more.</summary>
    Good,
    /// <summary>80 % or more.</summary>
    Fair,
    Poor,
}

/// <summary>
/// What a polar says about the boat as she sails, for every page that shows it.
/// A figure whose input is missing is null.
/// </summary>
public readonly record struct PolarFigures
{
    private const double GoodRatio = 0.95;
    private const double FairRatio = 0.80;

    // Between these the boat reaches: she sails for speed, and the angle of the
    // best VMG is not one to steer for.
    private const double UpwindCourseBelowDeg = 70;
    private const double DownwindCourseAboveDeg = 110;

    /// <summary>True wind angle off the bow, 0 to 180 degrees on either tack.</summary>
    public double? TwaDeg { get; private init; }

    /// <summary>The polar's speed at this wind angle and speed.</summary>
    public double? TargetKn { get; private init; }

    /// <summary>The boat's speed as a part of <see cref="TargetKn"/>.</summary>
    public double? Ratio { get; private init; }

    /// <summary>The polar's best VMG on this side of the wind, upwind or
    /// downwind.</summary>
    public OptimalPoint? Optimum { get; private init; }

    /// <summary>The boat's speed made good to windward or to leeward.</summary>
    public double? VmgKn { get; private init; }

    /// <summary>Up to and including 90 degrees.</summary>
    public bool IsUpwind => TwaDeg <= 90;

    /// <summary>Beating or running, where <see cref="Optimum"/> is what to steer
    /// for.</summary>
    public bool OnVmgCourse => TwaDeg is < UpwindCourseBelowDeg or > DownwindCourseAboveDeg;

    public PolarBand? Band => Ratio switch
    {
        null => null,
        >= GoodRatio => PolarBand.Good,
        >= FairRatio => PolarBand.Fair,
        _ => PolarBand.Poor,
    };

    /// <summary><see cref="VmgKn"/> as a part of the optimum's.</summary>
    public double? VmgRatio => Optimum is { VmgKn: > 0 } best ? VmgKn / best.VmgKn : null;

    /// <summary>The VMG is at least 95 % of the optimum's.</summary>
    public bool OnTarget => VmgRatio >= GoodRatio;

    /// <param name="polar">The boat's polar; without one only the wind angle and
    /// the VMG are known.</param>
    /// <param name="speed">The boat's speed.</param>
    /// <param name="twaRad">True wind angle, radians, positive to starboard.</param>
    /// <param name="twsMs">True wind speed, m/s.</param>
    public static PolarFigures From(IPolarService polar, BoatSpeed speed, double? twaRad, double? twsMs)
    {
        if (twaRad is not double twa) return default;
        double twaDeg = Math.Abs(Angle.Wrap180(twa * GeoMath.RadToDeg));
        double? speedKn = speed.Ms is double ms ? Unit.Knots.FromSi(ms) : null;
        var figures = new PolarFigures { TwaDeg = twaDeg, VmgKn = speedKn * Math.Abs(Math.Cos(twa)) };
        if (twsMs is not double tws) return figures;

        double twsKn = Unit.Knots.FromSi(tws);
        double? targetKn = polar.GetTargetSpeed(twaDeg, twsKn);
        return figures with
        {
            TargetKn = targetKn,
            Ratio = targetKn > 0 ? speedKn / targetKn : null,
            Optimum = figures.IsUpwind ? polar.GetOptimalUpwind(twsKn) : polar.GetOptimalDownwind(twsKn),
        };
    }
}
