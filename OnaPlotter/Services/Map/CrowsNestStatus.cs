namespace OnaPlotter.Services.Map;

/// <summary>What the Layers panel says of the Crow's Nest points.</summary>
public enum CrowsNestStatus
{
    Ready,
    Loading,
    ZoomIn,
    /// <summary>Nothing came for this view yet; it is tried again.</summary>
    Failed,
    /// <summary>The box holds more points than are kept.</summary>
    Cut,
}
