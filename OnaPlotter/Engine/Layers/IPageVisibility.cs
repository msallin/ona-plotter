namespace OnaPlotter.Engine.Layers;

/// <summary>
/// Whether the page is hidden (a background tab, a locked tablet). The
/// engine's deadlines follow it (<c>GlEngineHost.SetPageHidden</c>), and so
/// does a layer that streams for the chart (the radar's spoke sockets).
/// </summary>
public interface IPageVisibility
{
    /// <summary>Calls <paramref name="onHidden"/> with the page's state now
    /// (once the browser side is there) and on every change; disposing the
    /// result stops it.</summary>
    IDisposable Watch(Action<bool> onHidden);
}

/// <summary>Outside the browser: the page is never hidden, so a watch hears
/// nothing.</summary>
public sealed class AlwaysVisiblePage : IPageVisibility
{
    public static AlwaysVisiblePage Instance { get; } = new();

    private AlwaysVisiblePage()
    {
    }

    public IDisposable Watch(Action<bool> onHidden) => Silent.Instance;

    private sealed class Silent : IDisposable
    {
        public static Silent Instance { get; } = new();

        public void Dispose()
        {
        }
    }
}

public static class PageVisibilityExtensions
{
    /// <summary>Calls <paramref name="onReturn"/> each time the page shows
    /// again after it was hidden, never for the state it is found in.
    /// Disposing the result stops it.</summary>
    public static IDisposable WatchReturn(this IPageVisibility page, Action onReturn)
    {
        bool wasHidden = false;
        return page.Watch(hidden =>
        {
            bool returned = wasHidden && !hidden;
            wasHidden = hidden;
            if (returned) onReturn();
        });
    }
}
