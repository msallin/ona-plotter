namespace OnaPlotter.Engine.Radar;

/// <summary>
/// Consumes the spoke frames of a <see cref="RadarStreamStateMachine"/>
/// and tells it what each one did to the picture; the state machine
/// turns that into stream states (live, noHeading) and the stale clock.
/// <see cref="RadarFrameProcessor"/> is the implementation; the picture's
/// owner wraps it to say when it cannot show what was painted.
/// </summary>
public interface IRadarFrameHandler
{
    /// <summary>Handles one frame. <paramref name="frame"/> is valid only
    /// during the call; <paramref name="stats"/> is the current socket's
    /// diagnostics, to note accepted and refused spokes in.</summary>
    RadarFrameOutcome HandleFrame(ReadOnlySpan<byte> frame, ref RadarSocketStats stats);
}

/// <summary>What one spoke frame did.</summary>
public enum RadarFrameOutcome
{
    /// <summary>The frame did not decode (see
    /// <see cref="RadarSocketStats.LastDecodeError"/>); nothing painted.</summary>
    BadFrame,
    /// <summary>No spoke passed the checks (no spokes, empty data, angle
    /// out of range); not evidence of a working stream.</summary>
    Refused,
    /// <summary>Spokes were accepted and at least one painted: live.</summary>
    Painted,
    /// <summary>Spokes were accepted but none could be placed north-up
    /// (no true heading, no wire bearing): noHeading.</summary>
    Unplaced,
    /// <summary>Spokes painted, but the owner has nowhere to put the
    /// picture (no antenna position, no live own fix): noFix. The stream
    /// is alive and the picture keeps painting off the chart, as
    /// <c>radarLayer.js</c> does.</summary>
    Unanchored,
    /// <summary>Spokes painted, but the owner cannot draw the picture (the
    /// GPU made no room for its textures): noGpu. The picture keeps
    /// painting, so it is current once it can be drawn again.</summary>
    Undrawable,
}
