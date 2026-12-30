using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using OnaPlotter.Engine.Layers;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// <see cref="IKeyboardInput"/> in the browser: <c>js/gl/glKeyboard.js</c>'s
/// document keydown listener (<see cref="ModuleLoader"/>), calling back with
/// each key it hands over (one string per key press, never per frame).
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed partial class GlKeyboard(ModuleLoader modules, Func<string[], Action<string, bool>, int> attach, Action<int> detach)
    : IKeyboardInput
{
    /// <summary>The <c>[JSImport]</c> module name.</summary>
    public const string ModuleName = "glKeyboard";

    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/gl/glKeyboard.js";

    private PageAttachment? _listener;

    public GlKeyboard() : this(PageModules.Loader, AttachJs, DetachJs)
    {
    }

    public async Task AttachAsync(string[] keys, Action<string, bool> onKey)
    {
        Detach();
        var listener = _listener = new PageAttachment(() => attach(keys, onKey), detach);
        await modules.Load(ModuleName, ModulePath);
        listener.Attach();
    }

    public void Detach() => _listener?.Dispose();

    [JSImport("attach", ModuleName)]
    private static partial int AttachJs(string[] keys,
        [JSMarshalAs<JSType.Function<JSType.String, JSType.Boolean>>] Action<string, bool> onKey);

    [JSImport("detach", ModuleName)]
    private static partial void DetachJs(int id);
}
