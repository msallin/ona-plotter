namespace OnaPlotter.Services.State;

/// <summary>
/// Chart-page state that chrome outside the Map page lays itself out
/// around. MainLayout turns it into classes on <c>.page</c>
/// (<c>page-map-bottom-panel</c>, <c>page-map-anchor-dragging</c>), which
/// alarm-banner.css uses to keep the phone alarm banner off the bottom band
/// (page classes rather than descendant <c>:has()</c> queries, like the
/// other page-state classes).
/// <para>
/// The Map page is the only writer: it reports after each render and
/// clears both flags when it is disposed.
/// </para>
/// </summary>
public sealed class MapChromeState
{
    /// <summary>
    /// A bottom edit panel is open: route or region editing, or the
    /// anchor drop / set-radius panel. So is a dialog over the chart
    /// (waypoint, note, region), which needs the same room.
    /// </summary>
    public bool BottomPanelOpen { get; private set; }

    /// <summary>
    /// The anchor is dragging, so the HUD shows the anchor alarm card
    /// (the tap target that opens the set-radius panel).
    /// </summary>
    public bool AnchorDragging { get; private set; }

    /// <summary>Raised when either flag changes, not on every report.</summary>
    public event Action? Changed;

    /// <summary>Reports the current state; a repeat of the current values is a no-op.</summary>
    public void Set(bool bottomPanelOpen, bool anchorDragging)
    {
        if (bottomPanelOpen == BottomPanelOpen && anchorDragging == AnchorDragging) return;
        BottomPanelOpen = bottomPanelOpen;
        AnchorDragging = anchorDragging;
        Changed?.Invoke();
    }
}
