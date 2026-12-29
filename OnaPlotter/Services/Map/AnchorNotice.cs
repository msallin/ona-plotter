using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Map;

/// <summary>What <see cref="AnchorWatchFlow"/> asks of the server.</summary>
public enum AnchorCommand { Raise, Drop, Move, SetRadius }

/// <summary>Something <see cref="AnchorWatchFlow"/> has to tell the helm, in
/// the words of <see cref="AnchorNoticeText"/>.</summary>
public abstract record AnchorNotice
{
    private AnchorNotice() { }

    public sealed record Raised : AnchorNotice;

    /// <summary>No answer to the raise: the anchor may be gone. Followed by
    /// <see cref="Raised"/> when it is, or by
    /// <see cref="RaiseNotConfirmed"/>.</summary>
    /// <param name="IsSetStopped">The raise stopped a move or radius that was
    /// out.</param>
    public sealed record RaiseUnanswered(bool IsSetStopped) : AnchorNotice;

    /// <summary>The anchor is still there a while after its raise: it is not
    /// waited for any more.</summary>
    public sealed record RaiseNotConfirmed : AnchorNotice;

    /// <summary>The server did not do it, or, for a move or a radius, did not
    /// answer.</summary>
    /// <param name="Command">What was asked.</param>
    /// <param name="Result">The answer.</param>
    /// <param name="IsAnchorMoved">The move sent with a radius went through
    /// before the radius failed.</param>
    /// <param name="IsSetStopped">The raise stopped a move or radius that was
    /// out.</param>
    /// <param name="IsAnchorGone">There is no anchor any more, though the raise
    /// was refused.</param>
    /// <param name="IsAnchorReplaced">The anchor that was to be raised is gone,
    /// and another one is down.</param>
    public sealed record Failed(AnchorCommand Command, ApiResult Result, bool IsAnchorMoved = false,
        bool IsSetStopped = false, bool IsAnchorGone = false, bool IsAnchorReplaced = false) : AnchorNotice;

    /// <summary>No move or radius was sent: a raise is, and the anchor is still
    /// to go.</summary>
    public sealed record RaiseInProgress : AnchorNotice;

    /// <summary>The server has the drop; its position is on its way.</summary>
    public sealed record DropPending : AnchorNotice;

    /// <summary>The drop is being sent.</summary>
    public sealed record DropInProgress : AnchorNotice;

    /// <summary>Nothing to drop at: the boat has no live position.</summary>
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

    /// <summary>There is no anchor any more: the radius panel closed, and a move
    /// or radius that was out is stopped.</summary>
    public sealed record AnchorGone : AnchorNotice;

    /// <summary>Another plotter changed the radius; the panel stays.</summary>
    public sealed record RadiusChanged(double Meters) : AnchorNotice;
}
