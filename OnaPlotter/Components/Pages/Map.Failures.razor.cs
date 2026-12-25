namespace OnaPlotter.Components.Pages;

/// <summary>
/// Keeps a failure in one thing the page does from the things beside it. A
/// call to the chart throws where it is made, so without these a layer that
/// fails would take the rest of the start, of a settings change or of an
/// event with it: the boat would stand still because a region cannot be
/// drawn. The data tick has steps of its own (<c>HandleDataChanged</c>).
/// </summary>
public partial class Map
{
    /// <summary>Runs one step that the next ones do not need. A failure is
    /// logged and tells the helm; not on a page that has left.</summary>
    /// <param name="action">What the step does, as the toast names it, e.g.
    /// "Show night mode".</param>
    private void Attempt(string action, Action step)
    {
        try { step(); }
        catch (Exception ex) { ReportFailure(ex, action); }
    }

    /// <inheritdoc cref="Attempt"/>
    private async Task AttemptAsync(string action, Func<Task> step)
    {
        try { await step(); }
        catch (Exception ex) { ReportFailure(ex, action); }
    }

    private void ReportFailure(Exception ex, string action)
    {
        if (!_disposing) Toasts.LogException(ex, action);
    }

    /// <summary>Runs <paramref name="work"/> on the renderer, for an event of
    /// a service, the chart or a timer. Nothing awaits it, and in the browser an
    /// exception that leaves an async void handler ends the runtime and the
    /// alarms with it, so every failure ends here.</summary>
    private async void HandleOnRenderer(Func<Task> work)
    {
        try { await InvokeAsync(work); }
        catch (ObjectDisposedException) { /* the page has left */ }
        catch (Exception ex)
        {
            if (!_disposing) Logger.LogHandledError("[map] handling an event failed", ex);
        }
    }

    private void HandleOnRenderer(Action work) => HandleOnRenderer(() =>
    {
        work();
        return Task.CompletedTask;
    });
}
