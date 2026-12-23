namespace OnaPlotter.Engine.Layers;

/// <summary>
/// Whether the page is hidden (a background tab, a locked tablet). The
/// engine's deadlines follow it (<c>GlEngineHost.SetPageHidden</c>), and so
/// does a layer that streams for the chart (the radar's spoke sockets), as
/// the Leaflet chart's <c>visibilitychange</c> listener does.
/// </summary>
public interface IPageVisibility
{
    /// <summary>Calls <paramref name="onHidden"/> with the page's state now
    /// (once the browser side is there) and on every change; disposing the
    /// result stops it.</summary>
    IDisposable Watch(Action<bool> onHidden);
}
