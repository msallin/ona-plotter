using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Map;

/// <summary>What <see cref="AnchorWatchFlow"/> asks of the server.</summary>
public enum AnchorCommand { Raise, Drop, Move, SetRadius }

/// <summary>Something <see cref="AnchorWatchFlow"/> has to tell the helm; the
/// page has the words.</summary>
public abstract record AnchorNotice
{
    private AnchorNotice() { }

    public sealed record Raised : AnchorNotice;

    /// <summary>The server did not do it, or did not answer.</summary>
    /// <param name="Command">What was asked.</param>
    /// <param name="Result">The answer.</param>
    /// <param name="IsAnchorMoved">The move sent with a radius went through
    /// before the radius failed.</param>
    public sealed record Failed(AnchorCommand Command, ApiResult Result, bool IsAnchorMoved = false) : AnchorNotice;

    /// <summary>The server has the drop; its position is on its way.</summary>
    public sealed record DropPending : AnchorNotice;

    /// <summary>The drop is being sent.</summary>
    public sealed record DropInProgress : AnchorNotice;

    /// <summary>Nothing to drop at: the boat has no position.</summary>
    public sealed record NoFix : AnchorNotice;

    /// <param name="IsArmed">Its radius is set already.</param>
    public sealed record Dropped(bool IsArmed) : AnchorNotice;

    /// <summary>No answer to the drop: it may be down.</summary>
    /// <param name="IsCourseActive">The course was left alone.</param>
    public sealed record DropUnanswered(bool IsCourseActive) : AnchorNotice;

    /// <summary>Another plotter's armed anchor is down; the Drop panel
    /// closed.</summary>
    /// <param name="IsCourseActive">A drop was sent, and the course left
    /// alone.</param>
    public sealed record DroppedElsewhere(bool IsCourseActive = false) : AnchorNotice;

    /// <summary>The anchor is down, but the course is still active.</summary>
    /// <param name="Error">Why, when the server said.</param>
    public sealed record CourseNotStopped(string? Error) : AnchorNotice;

    public sealed record Moved : AnchorNotice;

    /// <summary>The panel closed: its anchor is no longer the one it opened
    /// for.</summary>
    /// <param name="Why">What happened to it.</param>
    /// <param name="IsAnchorMoved">Our own move had gone through.</param>
    public sealed record Superseded(AnchorSuperseded Why, bool IsAnchorMoved = false) : AnchorNotice;

    /// <summary>The panel closed: there is no anchor any more.</summary>
    public sealed record AnchorGone : AnchorNotice;

    /// <summary>The panel closed: the armed anchor lost its radius.</summary>
    public sealed record RadiusCleared : AnchorNotice;

    /// <summary>Another plotter changed the radius; the panel stays.</summary>
    public sealed record RadiusChanged(double Meters) : AnchorNotice;
}
