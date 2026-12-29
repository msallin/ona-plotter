using OnaPlotter.Models;

namespace OnaPlotter.Services;

/// <summary>
/// The speed a polar is compared with, and the instrument it comes from. A
/// polar gives speed through the water, so the log is asked; in a current SOG
/// is another speed.
/// </summary>
/// <param name="Ms">Speed in m/s, null while the instrument is not live.</param>
/// <param name="Channel">The log, or SOG on a boat without one.</param>
public readonly record struct BoatSpeed(double? Ms, InstrumentChannel Channel)
{
    public bool IsByLog => Channel == InstrumentChannel.SpeedThroughWater;

    /// <summary>
    /// SOG stands in only on a boat whose log was never heard: one that fell
    /// silent gives no speed, as a figure that changes its meaning unasked would
    /// read as a change of trim. The smoothed speeds are taken where there are
    /// any.
    /// </summary>
    public static BoatSpeed For(NavigationData data, double? smoothedLog = null, double? smoothedSog = null) =>
        data.HasReading(InstrumentChannel.SpeedThroughWater)
            ? new(Smoothed(data.SpeedThroughWater, smoothedLog), InstrumentChannel.SpeedThroughWater)
            : new(Smoothed(data.SpeedOverGround, smoothedSog), InstrumentChannel.SpeedOverGround);

    private static double? Smoothed(double? live, double? mean) => live is null ? null : mean ?? live;
}
