using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using OnaPlotter.Engine.Layers;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// <see cref="IPageOverlay"/> in the browser: <c>js/gl/glPageOverlay.js</c>
/// (<see cref="ModuleLoader"/>), loaded when made. Until it is loaded it
/// reports nothing over the chart and does not vibrate.
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed partial class GlPageOverlay : IPageOverlay
{
    /// <summary>The <c>[JSImport]</c> module name.</summary>
    public const string ModuleName = "glPageOverlay";

    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/gl/glPageOverlay.js";

    private readonly string _elementId;
    private readonly ModuleLoader _modules;
    private readonly Func<string, double, double, bool> _coveredAt;
    private readonly Action<int> _vibrate;

    /// <param name="elementId">The page's element the map draws in.</param>
    /// <param name="logger">Where a failed load is reported; the next
    /// overlay made tries again.</param>
    public GlPageOverlay(string elementId, ILogger logger) : this(elementId, logger, PageModules.Loader, CoveredAtJs, VibrateJs)
    {
    }

    internal GlPageOverlay(string elementId, ILogger logger, ModuleLoader modules, Func<string, double, double, bool> coveredAt,
        Action<int> vibrate)
    {
        _elementId = elementId;
        _modules = modules;
        _coveredAt = coveredAt;
        _vibrate = vibrate;
        _ = modules.Start(ModuleName, ModulePath, logger, "the page overlay probe");
    }

    public bool Covers(ScreenPoint point) => _modules.IsLoaded(ModuleName) && _coveredAt(_elementId, point.X, point.Y);

    public void Vibrate(int ms)
    {
        if (_modules.IsLoaded(ModuleName)) _vibrate(ms);
    }

    [JSImport("coveredAt", ModuleName)]
    private static partial bool CoveredAtJs(string elementId, double x, double y);

    [JSImport("vibrate", ModuleName)]
    private static partial void VibrateJs(int ms);
}
