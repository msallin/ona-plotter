namespace OnaPlotter.Services.Map;

/// <summary>
/// An edit the helm has in progress on the chart: a route or polygon
/// edit, a measurement or an anchor move. While it reports
/// <see cref="IsActive"/>, the Map page puts off a rebuild of the chart
/// engine (<see cref="MapEngineRestart"/>), so the chart never goes away
/// under the helm's hand. The chart's context menu reads one too (the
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
