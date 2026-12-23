namespace OnaPlotter.Services.Map;

/// <summary>What an <see cref="AnchorPanel"/> is for.</summary>
public enum AnchorPanelStep
{
    /// <summary>No anchor is down: drop one.</summary>
    Drop,
    /// <summary>The anchor has no radius, or is on its way: set the first one.
    /// Another plotter's radius closes the panel, as Set would overwrite
    /// it.</summary>
    FirstArm,
    /// <summary>The anchor is armed: change its radius.</summary>
    Adjust,
}

/// <summary>
/// One opening of the anchor panel. Each opening is a new object, so a command
/// whose answer comes late can tell whether its own panel is still the open
/// one. <see cref="AnchorWatchFlow"/> alone changes it.
/// </summary>
public sealed class AnchorPanel
{
    public AnchorPanelStep Step { get; internal set; }

    /// <summary>The radius the server had when the panel opened; null when
    /// there was none.</summary>
    public int? InitialRadiusMeters { get; internal set; }

    /// <summary>Whether the panel starts on Auto.</summary>
    public bool IsAutoPicked { get; internal set; }

    /// <summary>Whether the radius step can be closed without a radius. Not
    /// when it follows a drop: step 2 is not to be skipped.</summary>
    public bool CanClose { get; internal init; }

    /// <summary>First arm: where the anchor was when the panel opened, or where
    /// we moved it since. Null while the dropped pin has not arrived: the
    /// first one seen is ours.</summary>
    internal (double Lat, double Lon)? Pin { get; set; }

    /// <summary>First arm: where a move was sent that got no answer. The server
    /// may have put the anchor there.</summary>
    internal (double Lat, double Lon)? UnansweredMove { get; set; }

    /// <summary>Adjust: the server's radius the helm knows of, from the opening
    /// or a notice since.</summary>
    internal double? KnownRadiusMeters { get; set; }
}
