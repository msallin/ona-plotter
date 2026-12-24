namespace OnaPlotter.Engine.Radar;

/// <summary>
/// A spoke stream's state, as <see cref="RadarStreamStateMachine"/> tracks
/// it and the overlay host reports it to the radar overlay manager.
/// <para>When adding a state: teach <c>RadarStreamChip</c> and the manager
/// what it means.</para>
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
    /// <summary>Spokes arriving and painted, but there is no live own fix
    /// to centre the picture on; it is off the chart.</summary>
    NoFix,
    /// <summary>Spokes arriving and painted, but the chart's engine cannot
    /// draw the picture (the GPU made no room for its textures); nothing of
    /// it is on the chart.</summary>
    NoGpu,
}
