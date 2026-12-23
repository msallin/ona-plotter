namespace OnaPlotter.Engine.Radar;

/// <summary>Why the last refused spoke (or frame) of a socket painted
/// nothing; named in the close and replace logs.</summary>
public enum RadarRejectReason
{
    None,
    Decode,
    EmptyFrame,
    EmptyData,
    Angle,
    NoHeading,
    /// <summary>An angle, bearing or range that does not fit its uint32.</summary>
    ValueOutOfRange,
}

/// <summary>
/// One spoke socket's diagnostics, reset with every socket: frames,
/// accepted and refused spokes and the last refusal. Plain counters, so
/// noting a spoke costs the frame path nothing; text is built only for a
/// log line. The port of the counters in <c>radarSpokeSocket.js</c>.
/// <c>default</c> is a fresh socket's stats: the angles are stored plus
/// one, so a zeroed struct reads "none seen".
/// </summary>
public struct RadarSocketStats
{
    private long _maxAngleSeenPlusOne;
    private long _lastRejectAnglePlusOne;

    public int FramesReceived { get; private set; }

    public int SpokesAccepted { get; private set; }

    public int SpokesRejected { get; private set; }

    /// <summary>Largest wire angle seen; -1 before the first.</summary>
    public readonly long MaxAngleSeen => _maxAngleSeenPlusOne - 1;

    public RadarRejectReason LastReject { get; private set; }

    /// <summary>The out-of-range value of the last
    /// <see cref="RadarRejectReason.Angle"/> refusal; -1 before one.</summary>
    public readonly long LastRejectAngle => _lastRejectAnglePlusOne - 1;

    /// <summary>Why the last frame that failed to decode failed.</summary>
    public RadarDecodeError LastDecodeError { get; private set; }

    /// <summary>A frame arrived on the socket (the state machine counts them).</summary>
    public void NoteFrame() => FramesReceived++;

    /// <summary>A spoke passed the checks.</summary>
    public void NoteAccepted() => SpokesAccepted++;

    /// <summary>A spoke was refused for <paramref name="reason"/>;
    /// <paramref name="angle"/> is the out-of-range value of an
    /// <see cref="RadarRejectReason.Angle"/> refusal.</summary>
    public void NoteRefused(RadarRejectReason reason, long angle = -1)
    {
        SpokesRejected++;
        LastReject = reason;
        if (reason == RadarRejectReason.Angle) _lastRejectAnglePlusOne = angle + 1;
    }

    /// <summary>Names the last refusal without counting a refused spoke:
    /// a frame without spokes, a spoke not placed.</summary>
    public void NoteReject(RadarRejectReason reason) => LastReject = reason;

    /// <summary>A frame that did not decode.</summary>
    public void NoteBadFrame(RadarDecodeError error)
    {
        LastReject = RadarRejectReason.Decode;
        LastDecodeError = error;
    }

    /// <summary>A spoke's wire angle, for the largest one seen.</summary>
    public void NoteAngle(uint angle)
    {
        if (angle + 1L > _maxAngleSeenPlusOne) _maxAngleSeenPlusOne = angle + 1L;
    }

    /// <summary>The last refusal for a log line.
    /// Example: "angle out of range (2048, spokesPerRevolution 2048, max
    /// angle seen 4095)".</summary>
    public readonly string DescribeLastReject(int spokesPerRevolution) => LastReject switch
    {
        RadarRejectReason.None => "none",
        RadarRejectReason.Decode => $"decode error ({LastDecodeError})",
        RadarRejectReason.EmptyFrame => "frame without spokes",
        RadarRejectReason.EmptyData => "empty data",
        RadarRejectReason.Angle => $"angle out of range ({LastRejectAngle}, spokesPerRevolution {spokesPerRevolution}, max angle seen {MaxAngleSeen})",
        RadarRejectReason.NoHeading => "no heading",
        RadarRejectReason.ValueOutOfRange => "value past 32 bits",
        _ => throw new ArgumentOutOfRangeException(nameof(LastReject), LastReject, null),
    };
}
