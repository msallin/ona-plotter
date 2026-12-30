using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Map.Hud;

/// <summary>
/// Which target of the pilot the HUD shows. A last reported heading holds only
/// in auto: in any other mode it is left over from an earlier leg, and only a
/// live one counts.
/// </summary>
internal static class AutopilotTarget
{
    /// <summary>The target heading of <paramref name="channel"/>, radians.</summary>
    public static double? Rad(NavigationData data, InstrumentChannel channel) =>
        Holds(data) || data.IsLive(channel) ? data.Reported(channel) : null;

    /// <summary>The target heading in the helm's reference.</summary>
    public static DirectionReading? Heading(NavigationData data) =>
        Holds(data) ? data.AutopilotTargetHeadingReported : data.AutopilotTargetHeadingReading;

    /// <summary>The class that tells a last reported value from a live one.</summary>
    public static string CssClass(bool live) => live ? "" : "hud-last-reported";

    /// <inheritdoc cref="CssClass(bool)"/>
    public static string HeadingCssClass(NavigationData data) =>
        CssClass(data.AutopilotTargetHeadingReading is not null);

    private static bool Holds(NavigationData data) => AutopilotStates.IsAuto(data.AutopilotStateReported);
}
