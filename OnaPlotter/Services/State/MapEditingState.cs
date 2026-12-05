namespace OnaPlotter.Services.State;

/// <summary>
/// Whether the chart is in route or region edit mode, for chrome that
/// lives outside the Map page. MainLayout reads it to put
/// <c>page-map-editing</c> on <c>.page</c>, which app.css uses to move
/// the alarm banner off the edit bar on phones (a page class rather than
/// a descendant <c>:has()</c> query, like the other page-state classes).
/// <para>
/// The Map page is the only writer: it reports its edit mode after each
/// render and clears it when it is disposed.
/// </para>
/// </summary>
public sealed class MapEditingState
{
    /// <summary>True while a route or region is being edited.</summary>
    public bool Active { get; private set; }

    /// <summary>Raised when <see cref="Active"/> changes, not on every report.</summary>
    public event Action? Changed;

    /// <summary>Reports the current edit mode; a repeat of the current value is a no-op.</summary>
    public void Set(bool active)
    {
        if (active == Active) return;
        Active = active;
        Changed?.Invoke();
    }
}
