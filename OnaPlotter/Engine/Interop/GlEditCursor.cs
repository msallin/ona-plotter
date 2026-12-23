using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// The crosshair over the GL chart while measuring
/// (<c>js/gl/glEditCursor.js</c>, <see cref="PageModules"/>). Asked for
/// before the module is there it shows once it is; without the module the
/// chart keeps its cursor and measuring works.
/// </summary>
[SupportedOSPlatform("browser")]
public sealed partial class GlEditCursor
{
    /// <summary>The <c>[JSImport]</c> module name.</summary>
    public const string ModuleName = "glEditCursor";

    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/gl/glEditCursor.js";

    private readonly string _elementId;
    private bool _loaded;
    private bool _crosshair;

    /// <param name="elementId">The page's element the map draws in.</param>
    /// <param name="logger">Where a failed import is reported.</param>
    public GlEditCursor(string elementId, ILogger logger)
    {
        _elementId = elementId ?? throw new ArgumentNullException(nameof(elementId));
        ArgumentNullException.ThrowIfNull(logger);
        _ = PageModules.Start(ModuleName, ModulePath, logger, "the measuring cursor", () =>
        {
            _loaded = true;
            if (_crosshair) SetCrosshairJs(_elementId, true);
        });
    }

    public void SetCrosshair(bool crosshair)
    {
        _crosshair = crosshair;
        if (_loaded) SetCrosshairJs(_elementId, crosshair);
    }

    [JSImport("setCrosshair", ModuleName)]
    private static partial void SetCrosshairJs(string elementId, bool crosshair);
}
