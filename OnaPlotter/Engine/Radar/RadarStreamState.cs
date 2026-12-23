namespace OnaPlotter.Engine.Radar;

/// <summary>
/// A spoke stream's state, as <see cref="RadarStreamStateMachine"/> tracks
/// it. Reported to C# consumers as the <see cref="SpokeStreamState"/>
/// strings (<see cref="RadarStreamStates.ToWire"/>), the ones the JS
/// socket reports, so the overlay host's <c>SpokeStreamStateChanged</c> and the
/// radar overlay manager see one vocabulary whichever engine runs the
/// stream.
/// <para>When adding a state: add it here, map it in
/// <see cref="RadarStreamStates.ToWire"/>, add the string to
/// <see cref="SpokeStreamState"/> and teach <c>RadarStreamChip</c> and
/// the manager what it means.</para>
/// </summary>
public enum RadarStreamState
{
    /// <summary>Socket opening, no spoke yet.</summary>
    Connecting,
    /// <summary>Spokes arriving and painted.</summary>
    Live,
    /// <summary>Socket open but no spoke for the staleness window; picture cleared.</summary>
    Stale,
    /// <summary>Socket closed (reconnecting), the picture cleared; or the
    /// page paused, the picture kept unseen for
    /// <see cref="RadarStreamStateMachine.Resume"/> to judge.</summary>
    Closed,
    /// <summary>Spokes arriving but none can be placed north-up.</summary>
    NoHeading,
    /// <summary>Spokes arriving and painted, but nothing says where the
    /// picture belongs (no antenna position, no live own fix); the picture
    /// is off the chart.</summary>
    NoFix,
    /// <summary>Spokes arriving and painted, but the chart's engine cannot
    /// draw the picture (the GPU made no room for its textures); nothing of
    /// it is on the chart.</summary>
    NoGpu,
    /// <summary>The overlay dropped itself (its map failed); the manager
    /// forgets it and reopens it.</summary>
    Dropped,
}

/// <summary>Wire strings of <see cref="RadarStreamState"/>.</summary>
public static class RadarStreamStates
{
    public static string ToWire(this RadarStreamState state) => state switch
    {
        RadarStreamState.Connecting => SpokeStreamState.Connecting,
        RadarStreamState.Live => SpokeStreamState.Live,
        RadarStreamState.Stale => SpokeStreamState.Stale,
        RadarStreamState.Closed => SpokeStreamState.Closed,
        RadarStreamState.NoHeading => SpokeStreamState.NoHeading,
        RadarStreamState.NoFix => SpokeStreamState.NoFix,
        RadarStreamState.NoGpu => SpokeStreamState.NoGpu,
        RadarStreamState.Dropped => SpokeStreamState.Dropped,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };
}

/// <summary>
/// The spoke-stream states the JS overlay reports through
/// the overlay host's <c>SpokeStreamStateChanged</c>. Strings on
/// the wire (JS emits them); constants here so C# readers never spell
/// them by hand.
/// </summary>
public static class SpokeStreamState
{
    /// <summary>Socket opening, no spoke yet.</summary>
    public const string Connecting = "connecting";
    /// <summary>Spokes arriving and painted.</summary>
    public const string Live = "live";
    /// <summary>Socket open but no spoke for the staleness window; the
    /// canvas is cleared.</summary>
    public const string Stale = "stale";
    /// <summary>Socket closed (reconnecting) or the page paused; the
    /// canvas is cleared, but on the GL chart a paused page keeps its
    /// picture (see <see cref="RadarStreamState.Closed"/>).</summary>
    public const string Closed = "closed";
    /// <summary>Spokes arriving but none can be placed north-up: no
    /// true heading and no wire bearing.</summary>
    public const string NoHeading = "noHeading";
    /// <summary>Spokes arriving but nothing says where to place them: no
    /// antenna position on the spokes and no live own fix.</summary>
    public const string NoFix = "noFix";
    /// <summary>Spokes arriving but the chart's engine cannot draw the
    /// picture (no GPU room for it). Reported by the GL chart only.</summary>
    public const string NoGpu = "noGpu";
    /// <summary>The JS layer dropped the overlay on its own (its map
    /// failed). Never recorded as a state: the manager forgets the
    /// overlay and reopens it on an immediate auto pass.</summary>
    public const string Dropped = "dropped";
}
