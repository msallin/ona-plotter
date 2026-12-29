using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using OnaPlotter.Engine.Layers;

namespace OnaPlotter.Engine.Interop;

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
