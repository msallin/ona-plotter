namespace OnaPlotter.Models;

/// <summary>
/// The own-ship instrument readings that go stale: one per Signal K path.
/// <see cref="NavigationData"/> keeps each one's freshness
/// (<see cref="InstrumentReadings"/>): once a channel is older than its
/// <see cref="InstrumentFreshness.StaleAfter"/>, the server withdrew it
/// (a null value) or it was never confirmed live, its getter reads null,
/// so the chart and the HUD stop drawing a dead instrument's last value as
/// if it were live.
/// <para>When adding a channel:</para>
/// <list type="number">
/// <item>Add the value here (at most 32: the stale and lost sets are
/// <c>int</c> bit masks).</item>
/// <item>Give it a threshold in <see cref="InstrumentFreshness.StaleAfter"/>
/// (<c>InstrumentFreshnessTests</c> fails for a channel without one).</item>
/// <item>Add its path to <c>NavigationData.Apply</c>'s switch (a
/// <c>Read</c> case) and to <c>NavigationData.ChannelOf</c> (nulls), and
/// expose its getter through <c>NavigationData.Live</c>.</item>
/// <item>Badge it where it is shown (<c>StaleBadges</c>).</item>
/// <item>If a healthy source may send it only when it changes, its case is
/// a <c>Report</c> instead of a <c>Read</c>, and its view shows
/// <see cref="NavigationData.Reported"/> marked as last reported while it
/// is not live.</item>
/// </list>
/// </summary>
public enum InstrumentChannel
{
    /// <summary><c>navigation.position</c>. Its last value stays readable
    /// (<see cref="NavigationData.Latitude"/>): the chart keeps the boat at
    /// its last fix, marked stale.</summary>
    Position,
    /// <summary><c>navigation.speedOverGround</c>.</summary>
    SpeedOverGround,
    /// <summary><c>navigation.courseOverGroundTrue</c>.</summary>
    CourseOverGroundTrue,
    /// <summary><c>navigation.courseOverGroundMagnetic</c>.</summary>
    CourseOverGroundMagnetic,
    /// <summary><c>navigation.headingTrue</c>.</summary>
    HeadingTrue,
    /// <summary><c>navigation.headingMagnetic</c>.</summary>
    HeadingMagnetic,
    /// <summary><c>environment.wind.angleApparent</c>.</summary>
    WindAngleApparent,
    /// <summary><c>environment.wind.speedApparent</c>.</summary>
    WindSpeedApparent,
    /// <summary><c>environment.wind.angleTrueWater</c>.</summary>
    WindAngleTrue,
    /// <summary><c>environment.wind.speedTrue</c>.</summary>
    WindSpeedTrue,
    /// <summary><c>environment.wind.directionTrue</c>.</summary>
    WindDirectionTrue,
    /// <summary><c>environment.current.setTrue</c>.</summary>
    CurrentSet,
    /// <summary><c>environment.current.drift</c>.</summary>
    CurrentDrift,
    /// <summary><c>environment.depth.belowKeel</c>.</summary>
    DepthBelowKeel,
    /// <summary><c>environment.depth.belowTransducer</c>.</summary>
    DepthBelowTransducer,
    /// <summary><c>environment.depth.belowSurface</c>.</summary>
    DepthBelowSurface,
    /// <summary><c>navigation.speedThroughWater</c> (paddlewheel / sonic log).</summary>
    SpeedThroughWater,
    /// <summary><c>navigation.anchor.currentRadius</c>: the anchor plugin's
    /// measured distance to the anchor. The alarm radius
    /// (<c>maxRadius</c>) is a setting, not a reading, and never goes
    /// stale.</summary>
    AnchorCurrentRadius,
    /// <summary><c>steering.autopilot.state</c>. A string, and some pilots
    /// send it only when it changes: see
    /// <see cref="NavigationData.AutopilotStateReported"/>.</summary>
    AutopilotState,
    /// <summary><c>steering.autopilot.target.headingTrue</c>; may be sent
    /// only when it changes, like the other two targets.</summary>
    AutopilotTargetHeadingTrue,
    /// <summary><c>steering.autopilot.target.headingMagnetic</c>.</summary>
    AutopilotTargetHeadingMagnetic,
    /// <summary><c>steering.autopilot.target.windAngleApparent</c>.</summary>
    AutopilotTargetWindAngle,
    /// <summary><c>steering.rudderAngle</c>.</summary>
    RudderAngle,
    /// <summary><c>steering.autopilot.rudderAngle</c>, which stands in
    /// while there is no live <see cref="RudderAngle"/>.</summary>
    AutopilotRudderAngle,
}

/// <summary>
/// How long each <see cref="InstrumentChannel"/> stays fresh after its
/// last live reading. Ona subscribes these paths with a 1 s period, but
/// signalk-server applies a period only to <c>fixed</c> rows: these
/// <c>ideal</c> rows carry every change at the source's own rate. The
/// thresholds are therefore counted in the sources' typical rates, each
/// several missed updates, so a Wi-Fi stall of a few seconds doesn't flag
/// a healthy instrument.
/// </summary>
public static class InstrumentFreshness
{
    /// <summary>Number of <see cref="InstrumentChannel"/> values.</summary>
    public static readonly int ChannelCount = Enum.GetValues<InstrumentChannel>().Length;

    /// <summary>Position, SOG and COG. NMEA 2000 sends position at 10 Hz
    /// (PGN 129025) and COG / SOG at 4 Hz (129026), NMEA 0183 RMC / VTG
    /// at 1 Hz. One receiver feeds all three, so they share one threshold
    /// and fail together: ten 1 Hz fixes.</summary>
    public static readonly TimeSpan PositionStaleAfter = TimeSpan.FromSeconds(10);

    /// <summary>Heading, true and magnetic. NMEA 2000 sends it at 10 Hz
    /// (PGN 127250), NMEA 0183 HDG / HDM / HDT at 1 to 10 Hz. It changes
    /// fastest (a tack turns the boat 90 degrees in a few seconds), so a
    /// heading 5 s old already turns a head-up chart and a radar picture
    /// the wrong way.</summary>
    public static readonly TimeSpan HeadingStaleAfter = TimeSpan.FromSeconds(5);

    /// <summary>Apparent and true wind angle, speed and direction. NMEA
    /// 2000 sends wind at 10 Hz (PGN 130306), NMEA 0183 MWV at about 1 Hz;
    /// true wind derived on the server (signalk-derived-data) arrives at
    /// the rate of its inputs. A shift that moves a layline takes tens of
    /// seconds, so 10 s keeps the laylines honest without flagging a
    /// 1 Hz sensor that skips a few beats.</summary>
    public static readonly TimeSpan WindStaleAfter = TimeSpan.FromSeconds(10);

    /// <summary>Current set and drift. NMEA 2000 sends them at 1 Hz
    /// (PGN 130577), NMEA 0183 VDR at 1 Hz, signalk-derived-data at the
    /// rate of heading, log and GPS. The current itself changes over
    /// minutes, so a value 30 s old still describes it; past that the
    /// source (or one of its inputs) has stopped.</summary>
    public static readonly TimeSpan CurrentStaleAfter = TimeSpan.FromSeconds(30);

    /// <summary>Depth below keel, transducer and surface. NMEA 2000 sends
    /// water depth at 1 Hz (PGN 128267), NMEA 0183 DBT / DPT at 1 Hz.
    /// Sounders drop single pings in aeration, prop wash or a steep
    /// bottom, so 10 s (the depth card's long-standing "stale" edge) lets
    /// those pass; past it the number is no longer what is under the
    /// boat. The SHALLOW alarm keeps the last known depth up to
    /// <see cref="LostAfter"/>, then DEPTH LOST takes over.</summary>
    public static readonly TimeSpan DepthStaleAfter = TimeSpan.FromSeconds(10);

    /// <summary>The anchor plugin's measured distance to the anchor. It
    /// recomputes it on every position fix, so it lives and dies with the
    /// GPS: the position threshold. The drag check keeps the last known
    /// distance up to <see cref="LostAfter"/>, as POSITION LOST does for
    /// the fix.</summary>
    public static readonly TimeSpan AnchorRadiusStaleAfter = TimeSpan.FromSeconds(10);

    /// <summary>Speed through water. NMEA 2000 sends it at 1 Hz (PGN
    /// 128259), NMEA 0183 VHW at 1 Hz: ten missed updates, as for SOG, so
    /// the SOG / STW pair the helm compares goes stale together.</summary>
    public static readonly TimeSpan SpeedThroughWaterStaleAfter = TimeSpan.FromSeconds(10);

    /// <summary>The autopilot's state, its targets and the rudder. The
    /// pilots on a bus repeat them about once a second (SeaTalk gateways at
    /// 1 to 2 Hz, NMEA 2000 rudder, PGN 127245, at 10 Hz): ten missed
    /// updates. Pilots that send only changes go stale between them;
    /// <see cref="InstrumentReadings.IsLastReported"/> keeps their last
    /// word apart.</summary>
    public static readonly TimeSpan SteeringStaleAfter = TimeSpan.FromSeconds(10);

    /// <summary>Age at which a reading is lost, not just stale: its last
    /// known value stops feeding the alarms that ride through a short
    /// gap (CPA on the last own motion, SHALLOW on the last depth, the
    /// anchor drag check), and POSITION LOST (fix or motion) and DEPTH
    /// LOST take over. Later than the stale thresholds on purpose: the
    /// chart and HUD show a stale reading at once, the alarm sounds only
    /// once the reading is truly gone (the <see cref="FieldFreshness.Dead"/>
    /// edge).</summary>
    public static readonly TimeSpan LostAfter = TimeSpan.FromSeconds(30);

    /// <summary>The threshold for <paramref name="channel"/>.</summary>
    public static TimeSpan StaleAfter(InstrumentChannel channel) => channel switch
    {
        InstrumentChannel.Position
            or InstrumentChannel.SpeedOverGround
            or InstrumentChannel.CourseOverGroundTrue
            or InstrumentChannel.CourseOverGroundMagnetic => PositionStaleAfter,
        InstrumentChannel.HeadingTrue
            or InstrumentChannel.HeadingMagnetic => HeadingStaleAfter,
        InstrumentChannel.WindAngleApparent
            or InstrumentChannel.WindSpeedApparent
            or InstrumentChannel.WindAngleTrue
            or InstrumentChannel.WindSpeedTrue
            or InstrumentChannel.WindDirectionTrue => WindStaleAfter,
        InstrumentChannel.CurrentSet
            or InstrumentChannel.CurrentDrift => CurrentStaleAfter,
        InstrumentChannel.DepthBelowKeel
            or InstrumentChannel.DepthBelowTransducer
            or InstrumentChannel.DepthBelowSurface => DepthStaleAfter,
        InstrumentChannel.AnchorCurrentRadius => AnchorRadiusStaleAfter,
        InstrumentChannel.SpeedThroughWater => SpeedThroughWaterStaleAfter,
        InstrumentChannel.AutopilotState
            or InstrumentChannel.AutopilotTargetHeadingTrue
            or InstrumentChannel.AutopilotTargetHeadingMagnetic
            or InstrumentChannel.AutopilotTargetWindAngle
            or InstrumentChannel.RudderAngle
            or InstrumentChannel.AutopilotRudderAngle => SteeringStaleAfter,
        _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, "No stale threshold for this channel"),
    };

    /// <summary>The bit of <paramref name="channel"/> in the stale and lost
    /// masks (<see cref="NavigationData.StaleInstruments"/>).</summary>
    public static int Bit(InstrumentChannel channel) => 1 << (int)channel;

    /// <summary>Bits of the five wind channels.</summary>
    public static readonly int WindBits =
        Bit(InstrumentChannel.WindAngleApparent) | Bit(InstrumentChannel.WindSpeedApparent)
        | Bit(InstrumentChannel.WindAngleTrue) | Bit(InstrumentChannel.WindSpeedTrue)
        | Bit(InstrumentChannel.WindDirectionTrue);

    /// <summary>Bits of the three depth channels.</summary>
    public static readonly int DepthBits =
        Bit(InstrumentChannel.DepthBelowKeel) | Bit(InstrumentChannel.DepthBelowTransducer)
        | Bit(InstrumentChannel.DepthBelowSurface);

    /// <summary>Bits of the two heading channels.</summary>
    public static readonly int HeadingBits =
        Bit(InstrumentChannel.HeadingTrue) | Bit(InstrumentChannel.HeadingMagnetic);

    /// <summary>Bits of the two rudder channels.</summary>
    public static readonly int RudderBits =
        Bit(InstrumentChannel.RudderAngle) | Bit(InstrumentChannel.AutopilotRudderAngle);

    /// <summary>Bits of the two autopilot target headings.</summary>
    public static readonly int AutopilotTargetHeadingBits =
        Bit(InstrumentChannel.AutopilotTargetHeadingTrue) | Bit(InstrumentChannel.AutopilotTargetHeadingMagnetic);

    /// <summary>Bits of the two COG channels.</summary>
    public static readonly int CogBits =
        Bit(InstrumentChannel.CourseOverGroundTrue) | Bit(InstrumentChannel.CourseOverGroundMagnetic);
}
