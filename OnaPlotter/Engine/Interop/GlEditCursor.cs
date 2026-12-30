using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// The crosshair over the chart while measuring
/// (<c>js/gl/glEditCursor.js</c>, <see cref="ModuleLoader"/>). Asked for
/// before the module is there it shows once it is; without the module the
/// chart keeps its cursor and measuring works.
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed partial class GlEditCursor
{
    /// <summary>The <c>[JSImport]</c> module name.</summary>
    public const string ModuleName = "glEditCursor";

    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/gl/glEditCursor.js";

    private readonly string _elementId;
    private readonly ModuleLoader _modules;
    private readonly Action<string, bool> _setCrosshair;
    private bool _crosshair;

    /// <param name="elementId">The page's element the map draws in.</param>
    /// <param name="logger">Where a failed load is reported.</param>
    public GlEditCursor(string elementId, ILogger logger) : this(elementId, logger, PageModules.Loader, SetCrosshairJs)
    {
    }

    internal GlEditCursor(string elementId, ILogger logger, ModuleLoader modules, Action<string, bool> setCrosshair)
    {
        _elementId = elementId;
        _modules = modules;
        _setCrosshair = setCrosshair;
        _ = modules.Start(ModuleName, ModulePath, logger, "the measuring cursor", () =>
        {
            if (_crosshair) setCrosshair(elementId, true);
        });
    }

    public void SetCrosshair(bool crosshair)
    {
        _crosshair = crosshair;
        if (_modules.IsLoaded(ModuleName)) _setCrosshair(_elementId, crosshair);
    }

    [JSImport("setCrosshair", ModuleName)]
    private static partial void SetCrosshairJs(string elementId, bool crosshair);
}
