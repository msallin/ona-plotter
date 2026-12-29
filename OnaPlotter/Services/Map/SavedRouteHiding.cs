using OnaPlotter.Engine.Facades;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Keeps the saved line of the active route off the chart, and brings it back
/// when another route, or none, is active. Under the active overlay it would
/// show as a double stroke that confuses progress with plan.
/// </summary>
/// <param name="map">The chart.</param>
/// <param name="restore">Draws the saved line of the route with this id; it
/// may throw.</param>
/// <param name="time">Clock of the retries.</param>
/// <param name="logger">Gets the lines that failed to come back.</param>
internal sealed class SavedRouteHiding(IMapLayerSource map, Action<string> restore, TimeProvider time, ILogger logger)
{
    /// <summary>Wait before a line that failed to come back is tried
    /// again.</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    // Former active routes whose line is to be put back.
    private List<string> _due = [];
    private DateTimeOffset _dueAt;

    /// <summary>Id of the route whose line is hidden; null when none
    /// is.</summary>
    public string? HiddenId { get; private set; }

    /// <summary>Has the line of the former active route put back.</summary>
    /// <param name="activeId">Id of the active route; null while none
    /// is.</param>
    public void Release(string? activeId)
    {
        if (HiddenId is not { } former || former == activeId) return;
        HiddenId = null;
        _due.Add(former);
        _dueAt = default;
    }

    /// <summary>Puts the lines that are due back. One that fails is tried again
    /// by a call after <see cref="RetryDelay"/>.</summary>
    /// <param name="activeId">Id of the active route, whose line stays
    /// off.</param>
    /// <param name="enabled">Ids of the saved routes switched on.</param>
    public void RestoreDue(string? activeId, IReadOnlySet<string> enabled)
    {
        if (_due.Count == 0 || time.GetUtcNow() < _dueAt) return;
        var due = _due;
        _due = [];
        foreach (var id in due)
        {
            if (id == activeId || !enabled.Contains(id)) continue;
            try
            {
                restore(id);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[active-route] saved route {Id} not redrawn; it is tried again", id);
                _due.Add(id);
                _dueAt = time.GetUtcNow() + RetryDelay;
            }
        }
    }

    /// <summary>Takes the line of the active route off the chart.</summary>
    /// <param name="activeId">Id of the active route.</param>
    /// <param name="enabled">Ids of the saved routes switched on.</param>
    public void Hide(string activeId, IReadOnlySet<string> enabled)
    {
        HiddenId = activeId;
        if (enabled.Contains(activeId)) map.Layers.Routes.RemoveRoute(activeId);
    }
}
