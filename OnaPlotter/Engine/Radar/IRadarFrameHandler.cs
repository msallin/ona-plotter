namespace OnaPlotter.Engine.Radar;

/// <summary>
/// Consumes the spoke frames of a <see cref="RadarStreamStateMachine"/>
/// and tells it what each one did to the picture
/// (<see cref="RadarFrameOutcome"/>); the state machine turns that into
/// stream states and the stale clock.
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
    /// (no true heading, no wire bearing): NoHeading.</summary>
    Unplaced,
    /// <summary>Spokes painted, but the owner has nowhere to put the picture
    /// (no live own fix): NoFix. The stream is alive and the picture keeps
    /// painting off the chart.</summary>
    Unanchored,
    /// <summary>Spokes painted, but the owner cannot draw the picture (the
    /// GPU made no room for its textures): NoGpu. The picture keeps
    /// painting, so it is current once it can be drawn again.</summary>
    Undrawable,
}
