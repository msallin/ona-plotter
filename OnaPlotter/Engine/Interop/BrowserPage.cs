using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;

namespace OnaPlotter.Engine.Interop;

/// <summary>The page's listeners and probes where there is a page.</summary>
public static class BrowserPage
{
    /// <summary><see cref="GlKeyboard"/> in a browser; null elsewhere (the
    /// tests, which pass their own).</summary>
    public static IKeyboardInput? Keyboard() => OperatingSystem.IsBrowser() ? new GlKeyboard() : null;

    /// <summary><see cref="GlPageOverlay"/> for the map in element
    /// <paramref name="elementId"/> in a browser; null elsewhere.</summary>
    public static IPageOverlay? Overlay(string elementId, ILogger logger) =>
        OperatingSystem.IsBrowser() ? new GlPageOverlay(elementId, logger) : null;

    /// <summary><see cref="GlRangeScale"/> on the map in element
    /// <paramref name="elementId"/> in a browser; elsewhere (the tests) a
    /// chip that shows nothing, so the range scale is wired alike.</summary>
    public static Layers.OwnShip.IRangeScaleChip RangeScale(string elementId, ILogger logger) =>
        OperatingSystem.IsBrowser() ? new GlRangeScale(elementId, logger) : Layers.OwnShip.NoRangeScaleChip.Instance;

    /// <summary><see cref="GlPageVisibility"/> in a browser; elsewhere (the
    /// tests) a page that is never hidden.</summary>
    public static IPageVisibility Visibility(ILogger logger) =>
        OperatingSystem.IsBrowser() ? new GlPageVisibility(logger) : AlwaysVisiblePage.Instance;

    /// <summary><see cref="GlPopupFrame"/> for the map in element
    /// <paramref name="elementId"/> in a browser; elsewhere (the tests) a
    /// frame that never measures, so the popups are wired alike.</summary>
    public static IPopupFrame PopupFrame(string elementId, ILogger logger) =>
        OperatingSystem.IsBrowser() ? new GlPopupFrame(elementId, logger) : NoPopupFrame.Instance;

    /// <summary>Shows and hides the crosshair (<see cref="GlEditCursor"/>)
    /// over the map in element <paramref name="elementId"/> in a browser;
    /// elsewhere (the tests) nothing, so the chart is wired alike.</summary>
    public static Action<bool> Crosshair(string elementId, ILogger logger) =>
        OperatingSystem.IsBrowser() ? new GlEditCursor(elementId, logger).SetCrosshair : static _ => { };
}
