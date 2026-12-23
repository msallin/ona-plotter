namespace OnaPlotter.Models;

/// <summary>What a value's server timestamp tells about its age, see
/// <see cref="OnaPlotter.Services.ServerTime"/>.</summary>
public enum ObservationKind
{
    /// <summary>Observed at <see cref="Observation.Utc"/>, since the server's
    /// time was last told. Also a value without a timestamp, which counts
    /// from its arrival.</summary>
    Live,

    /// <summary>From before the server's time was last told, thus
    /// possibly from before its clock was set.</summary>
    Earlier,

    /// <summary>Clearly ahead of the server's time: now, if it is newer than
    /// the value before it, and otherwise of unknown age.</summary>
    Ahead,

    /// <summary>Out of the server's cache, with a timestamp ahead of its
    /// time or one its clock showed twice: of unknown age.</summary>
    Ageless,
}

/// <summary>When a value was observed.</summary>
/// <param name="Utc">On the client's clock, never ahead of it. The latest it
/// can have been if the timestamp tells no age.</param>
/// <param name="ServerTicks">The timestamp as the server sent it; 0 when it
/// sent none.</param>
/// <param name="Kind">What the timestamp tells.</param>
public readonly record struct Observation(DateTime Utc, long ServerTicks = 0, ObservationKind Kind = ObservationKind.Live)
{
    /// <summary>Two times further apart than this differ by more than the
    /// way the hello and the data took.</summary>
    public static readonly TimeSpan ClearGap = TimeSpan.FromSeconds(10);

    /// <summary>True for a timestamp that by itself tells no age.</summary>
    public bool IsUndated => Kind >= ObservationKind.Ahead;

    /// <summary>True when the server's timestamp is no newer than
    /// <paramref name="heldTicks"/> and it tells: once its clock was set
    /// back only data of since then is newer with a lower one.</summary>
    public bool IsReplayOf(long heldTicks) =>
        ServerTicks != 0 && heldTicks != 0
        && (ServerTicks == heldTicks || (ServerTicks < heldTicks && Kind != ObservationKind.Live));
}
