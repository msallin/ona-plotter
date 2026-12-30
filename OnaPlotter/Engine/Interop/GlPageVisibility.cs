using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// <see cref="Layers.IPageVisibility"/> in the browser:
/// <c>js/gl/glVisibility.js</c>'s one document <c>visibilitychange</c>
/// listener (<see cref="ModuleLoader"/>). A watch starts once the module is
/// loaded (the page's state then comes at once); a failed load is logged
/// and the watcher hears nothing, so the page counts as visible.
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed partial class GlPageVisibility(ILogger logger, ModuleLoader modules, Func<Action<bool>, int> watch, Action<int> unwatch)
    : Layers.IPageVisibility
{
    /// <summary>The <c>[JSImport]</c> module name.</summary>
    public const string ModuleName = "glVisibility";

    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/gl/glVisibility.js";

    public GlPageVisibility(ILogger logger) : this(logger, PageModules.Loader, WatchJs, UnwatchJs)
    {
    }

    public IDisposable Watch(Action<bool> onHidden)
    {
        var watcher = new PageAttachment(() => watch(onHidden), unwatch);
        _ = modules.Start(ModuleName, ModulePath, logger, "the page visibility listener", () => watcher.Attach());
        return watcher;
    }

    [JSImport("watch", ModuleName)]
    private static partial int WatchJs([JSMarshalAs<JSType.Function<JSType.Boolean>>] Action<bool> onHidden);

    [JSImport("unwatch", ModuleName)]
    private static partial void UnwatchJs(int id);
}
