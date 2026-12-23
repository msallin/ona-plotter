using Microsoft.AspNetCore.Components;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Shared;

/// <summary>
/// The "No live X" chip shown beside a reading that is not live
/// (<see cref="NavigationData.IsStale"/>): its number already reads "--",
/// the chip says the sensor went silent, as opposed to a boat without it.
/// One table for the HUD, the Dashboard and SailSteer, so every surface
/// words a dead instrument the same way. Each chip is built once.
/// </summary>
/// <example>
/// <c>@StaleBadges.For(Data, InstrumentChannel.SpeedOverGround)</c> renders
/// <c>&lt;span class="hud-stale-badge" title="..."&gt;No live SOG&lt;/span&gt;</c>
/// while SOG is stale, nothing otherwise.
/// </example>
public static class StaleBadges
{
    private static readonly MarkupString[] ByChannel = BuildByChannel();

    private static readonly MarkupString CogAtRest = Chip(
        "No COG at rest",
        "The GPS sends no course while the boat is stopped (no track below walking pace)");

    private static readonly MarkupString Wind = Chip(
        "No live wind", Title("wind data", InstrumentFreshness.WindStaleAfter));

    private static readonly MarkupString Heading = Chip(
        "No live HDG", Title("heading", InstrumentFreshness.HeadingStaleAfter));

    private static readonly MarkupString Current = Chip(
        "No live current", Title("current set / drift", InstrumentFreshness.CurrentStaleAfter));

    private static readonly MarkupString AutopilotLastReported = Chip(
        "Last reported",
        "This autopilot reports only changes, and none lately: the state and target shown are its last ones. Whether it is still running can't be told from here");

    private static readonly MarkupString Fix = Chip(
        "No live fix", "No live GPS fix: the position shown is the last one received, not where the boat is now");

    /// <summary>The chip for one channel, or null while it is live or was
    /// never received.</summary>
    public static MarkupString? For(NavigationData data, InstrumentChannel channel) =>
        data.IsStale(channel) ? ByChannel[(int)channel] : null;

    /// <summary>The chip for the position: also while a fix waits for its
    /// first live reading after a subscribe (<see cref="NavigationData.IsPositionStale"/>).</summary>
    public static MarkupString? Position(NavigationData data) => data.IsPositionStale ? Fix : null;

    /// <summary>The wind card's chip: any wind channel stale.</summary>
    public static MarkupString? AnyWind(NavigationData data) =>
        (data.StaleInstruments & InstrumentFreshness.WindBits) != 0 ? Wind : null;

    /// <summary>The heading chip (<see cref="NavigationData.IsHeadingStale"/>).</summary>
    public static MarkupString? AnyHeading(NavigationData data) => data.IsHeadingStale ? Heading : null;

    /// <summary>The current chip: set or drift stale.</summary>
    public static MarkupString? AnyCurrent(NavigationData data) =>
        data.IsStale(InstrumentChannel.CurrentSet) || data.IsStale(InstrumentChannel.CurrentDrift) ? Current : null;

    /// <summary>
    /// The chip for a COG readout that shows no value (<paramref name="shown"/>
    /// null) while a COG channel is stale. A boat at rest (live SOG below
    /// <see cref="Cpa.StationaryMs"/>) gets "No COG at rest": an NMEA 0183
    /// RMC sends an empty track then, which is no dead sensor.
    /// </summary>
    public static MarkupString? Cog(NavigationData data, double? shown)
    {
        if (shown is not null || (data.StaleInstruments & InstrumentFreshness.CogBits) == 0) return null;
        return data.SpeedOverGround is double sog && sog < Cpa.StationaryMs
            ? CogAtRest
            : ByChannel[(int)InstrumentChannel.CourseOverGroundTrue];
    }

    /// <summary>The autopilot's chip while its state is not live: that the
    /// state shown is the last one reported, or that there is none.</summary>
    public static MarkupString? Autopilot(NavigationData data) =>
        !data.HasReading(InstrumentChannel.AutopilotState) || data.IsLive(InstrumentChannel.AutopilotState) ? null
        : data.AutopilotStateReported is null ? ByChannel[(int)InstrumentChannel.AutopilotState]
        : AutopilotLastReported;

    /// <summary>The chip of an autopilot whose target fell silent in the
    /// mode that has one: a heading in auto, a wind angle in wind. In the
    /// others pilots send none.</summary>
    public static MarkupString? AutopilotTarget(NavigationData data)
    {
        string? state = data.AutopilotStateReported;
        bool gone = AutopilotStates.IsAuto(state)
            ? data.AutopilotTargetHeadingReported is null
              && (data.StaleInstruments & InstrumentFreshness.AutopilotTargetHeadingBits) != 0
            : AutopilotStates.IsWind(state)
              && data.Reported(InstrumentChannel.AutopilotTargetWindAngle) is null
              && data.IsStale(InstrumentChannel.AutopilotTargetWindAngle);
        return gone ? ByChannel[(int)InstrumentChannel.AutopilotTargetHeadingTrue] : null;
    }

    /// <summary>The rudder's chip: it had an angle, and neither path has a
    /// live one.</summary>
    public static MarkupString? Rudder(NavigationData data) =>
        data.RudderAngle is null && (data.StaleInstruments & InstrumentFreshness.RudderBits) != 0
            ? ByChannel[(int)InstrumentChannel.RudderAngle] : null;

    private static string Title(string what, TimeSpan after) =>
        $"No live {what} for {after.TotalSeconds:0} s or more: the last value is not shown";

    private static MarkupString Chip(string text, string title) =>
        new($"<span class=\"hud-stale-badge\" title=\"{title}\">{text}</span>");

    private static MarkupString[] BuildByChannel()
    {
        var chips = new MarkupString[InstrumentFreshness.ChannelCount];
        foreach (var c in Enum.GetValues<InstrumentChannel>())
        {
            var (label, what) = Label(c);
            chips[(int)c] = Chip($"No live {label}", Title(what, InstrumentFreshness.StaleAfter(c)));
        }
        return chips;
    }

    /// <summary>Short chip label and the longer tooltip noun per channel.</summary>
    private static (string Label, string What) Label(InstrumentChannel c) => c switch
    {
        InstrumentChannel.Position => ("fix", "GPS fix"),
        InstrumentChannel.SpeedOverGround => ("SOG", "SOG"),
        InstrumentChannel.CourseOverGroundTrue or InstrumentChannel.CourseOverGroundMagnetic => ("COG", "COG"),
        InstrumentChannel.HeadingTrue or InstrumentChannel.HeadingMagnetic => ("HDG", "heading"),
        InstrumentChannel.WindAngleApparent => ("AWA", "apparent wind angle"),
        InstrumentChannel.WindSpeedApparent => ("AWS", "apparent wind speed"),
        InstrumentChannel.WindAngleTrue => ("TWA", "true wind angle"),
        InstrumentChannel.WindSpeedTrue => ("TWS", "true wind speed"),
        InstrumentChannel.WindDirectionTrue => ("TWD", "true wind direction"),
        InstrumentChannel.CurrentSet => ("set", "current set"),
        InstrumentChannel.CurrentDrift => ("drift", "current drift"),
        InstrumentChannel.DepthBelowKeel
            or InstrumentChannel.DepthBelowTransducer
            or InstrumentChannel.DepthBelowSurface => ("depth", "depth"),
        InstrumentChannel.AnchorCurrentRadius => ("distance", "anchor distance"),
        InstrumentChannel.SpeedThroughWater => ("STW", "speed through water"),
        InstrumentChannel.AutopilotState => ("AP", "autopilot state"),
        InstrumentChannel.AutopilotTargetHeadingTrue
            or InstrumentChannel.AutopilotTargetHeadingMagnetic
            or InstrumentChannel.AutopilotTargetWindAngle => ("AP target", "autopilot target"),
        InstrumentChannel.RudderAngle or InstrumentChannel.AutopilotRudderAngle => ("rudder", "rudder angle"),
        _ => throw new ArgumentOutOfRangeException(nameof(c), c, "No badge label for this channel"),
    };
}
