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

    /// <summary>The server's radius, followed while the panel is open; null
    /// when there is none.</summary>
    public double? RadiusMeters { get; internal set; }

    /// <summary>Whether the panel starts on Auto.</summary>
    public bool IsAutoPicked { get; internal set; }

    /// <summary>Whether the radius step can be closed without a radius. Not
    /// when it follows a drop: step 2 is not to be skipped.</summary>
    public bool CanClose { get; internal init; }

    /// <summary>Where the anchor was when the panel opened, or our dropped
    /// pin since; null until that is here. A first radius is only for an
    /// anchor there.</summary>
    internal (double Lat, double Lon)? Pin { get; set; }

    /// <summary>Adjust: the server's radius the helm knows of, from the opening
    /// or a notice since.</summary>
    internal double? KnownRadiusMeters { get; set; }
}
