namespace OnaPlotter.Services.State;

/// <summary>
/// Whether the chart shows a bottom edit panel (route or region editing,
/// the anchor drop / set-radius panel), for chrome that lives outside the
/// Map page. MainLayout reads it to put <c>page-map-bottom-panel</c> on
/// <c>.page</c>, which app.css uses to move the alarm banner off the
/// panel on phones (a page class rather than a descendant <c>:has()</c>
/// query, like the other page-state classes).
/// <para>
/// The Map page is the only writer: it reports after each render and
/// clears the flag when it is disposed.
/// </para>
/// </summary>
public sealed class MapBottomPanelState
{
    /// <summary>True while a bottom edit panel is open.</summary>
    public bool Open { get; private set; }

    /// <summary>Raised when <see cref="Open"/> changes, not on every report.</summary>
    public event Action? Changed;

    /// <summary>Reports whether a panel is open; a repeat of the current value is a no-op.</summary>
    public void Set(bool open)
    {
        if (open == Open) return;
        Open = open;
        Changed?.Invoke();
    }
}
