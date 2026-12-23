namespace OnaPlotter.Services.Map;

/// <summary>
/// An edit the helm has in progress on the chart: a route or polygon
/// edit, a measurement or an anchor move. The contract the Map page's
/// engine reset checks: while any session reports <see cref="IsActive"/>,
/// a re-initialisation or engine switch waits, unless the GPU context is
/// actually lost, so a reset the helm didn't need never throws away
/// half-finished work. The GL chart's context menu reads one too (the
/// edits that own the presses, <c>MapInitRequest.Edits</c>): while it is
/// active, no long-press, right-click or tap reaches the page.
/// </summary>
public interface IEditSessionState
{
    /// <summary>True from the moment the edit starts until it is
    /// stopped, saved or cancelled, whether or not it holds any points
    /// yet.</summary>
    bool IsActive { get; }
}
