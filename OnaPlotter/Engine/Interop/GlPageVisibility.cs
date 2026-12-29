using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace OnaPlotter.Engine.Interop;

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
