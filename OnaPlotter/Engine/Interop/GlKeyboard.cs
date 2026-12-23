using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Facades;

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

    /// <summary><see cref="GlPageVisibility"/> in a browser; null elsewhere
    /// (the tests, which pass their own).</summary>
    public static Layers.IPageVisibility? Visibility(ILogger logger) =>
        OperatingSystem.IsBrowser() ? new GlPageVisibility(logger) : null;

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

/// <summary>
/// <see cref="Layers.IPageVisibility"/> in the browser:
/// <c>js/gl/glVisibility.js</c>'s one document <c>visibilitychange</c>
/// listener (<see cref="PageModules"/>). A watch starts once the module is
/// imported (the page's state then comes at once); a failed import is logged
/// and the watcher hears nothing, so the page counts as visible.
/// </summary>
[SupportedOSPlatform("browser")]
public sealed partial class GlPageVisibility(ILogger logger) : Layers.IPageVisibility
{
    /// <summary>The <c>[JSImport]</c> module name.</summary>
    public const string ModuleName = "glVisibility";

    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/gl/glVisibility.js";

    public IDisposable Watch(Action<bool> onHidden)
    {
        ArgumentNullException.ThrowIfNull(onHidden);
        var watch = new Watcher();
        _ = PageModules.Start(ModuleName, ModulePath, logger, "the page visibility listener", () =>
        {
            if (!watch.Disposed) watch.Id = WatchJs(onHidden);
        });
        return watch;
    }

    private sealed class Watcher : IDisposable
    {
        public bool Disposed { get; private set; }
        public int Id { get; set; }

        public void Dispose()
        {
            if (Disposed) return;
            Disposed = true;
            if (Id != 0) UnwatchJs(Id);
        }
    }

    [JSImport("watch", ModuleName)]
    private static partial int WatchJs([JSMarshalAs<JSType.Function<JSType.Boolean>>] Action<bool> onHidden);

    [JSImport("unwatch", ModuleName)]
    private static partial void UnwatchJs(int id);
}

/// <summary>
/// <see cref="IKeyboardInput"/> in the browser: <c>js/gl/glKeyboard.js</c>'s
/// document keydown listener (<see cref="PageModules"/>), calling back with
/// each key it hands over (one string per key press, never per frame).
/// </summary>
[SupportedOSPlatform("browser")]
public sealed partial class GlKeyboard : IKeyboardInput
{
    /// <summary>The <c>[JSImport]</c> module name.</summary>
    public const string ModuleName = "glKeyboard";

    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/gl/glKeyboard.js";

    // The listener's id in the module; 0 for none.
    private int _id;

    public async Task AttachAsync(string[] keys, Action<string, bool> onKey)
    {
        await PageModules.Import(ModuleName, ModulePath);
        await DetachAsync();
        _id = Attach(keys, onKey);
    }

    public Task DetachAsync()
    {
        int id = _id;
        _id = 0;
        if (id != 0) Detach(id);
        return Task.CompletedTask;
    }

    [JSImport("attach", ModuleName)]
    private static partial int Attach(string[] keys,
        [JSMarshalAs<JSType.Function<JSType.String, JSType.Boolean>>] Action<string, bool> onKey);

    [JSImport("detach", ModuleName)]
    private static partial void Detach(int id);
}

/// <summary>
/// <see cref="IPageOverlay"/> in the browser: <c>js/gl/glPageOverlay.js</c>
/// (<see cref="PageModules"/>), imported when made. Until it is loaded it
/// reports nothing over the chart and does not vibrate.
/// </summary>
[SupportedOSPlatform("browser")]
public sealed partial class GlPageOverlay : IPageOverlay
{
    /// <summary>The <c>[JSImport]</c> module name.</summary>
    public const string ModuleName = "glPageOverlay";

    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/gl/glPageOverlay.js";

    private readonly string _elementId;

    /// <param name="elementId">The page's element the map draws in.</param>
    /// <param name="logger">Where a failed import is reported; the next
    /// overlay made tries again.</param>
    public GlPageOverlay(string elementId, ILogger logger)
    {
        _elementId = elementId ?? throw new ArgumentNullException(nameof(elementId));
        _ = PageModules.Start(ModuleName, ModulePath, logger ?? throw new ArgumentNullException(nameof(logger)), "the page overlay probe");
    }

    public bool Covers(ScreenPoint point) => PageModules.IsLoaded(ModuleName) && CoveredAt(_elementId, point.X, point.Y);

    public void Vibrate(int ms)
    {
        if (PageModules.IsLoaded(ModuleName)) VibrateJs(ms);
    }

    [JSImport("coveredAt", ModuleName)]
    private static partial bool CoveredAt(string elementId, double x, double y);

    [JSImport("vibrate", ModuleName)]
    private static partial void VibrateJs(int ms);
}
