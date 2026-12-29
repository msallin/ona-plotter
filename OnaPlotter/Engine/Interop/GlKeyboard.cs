using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using OnaPlotter.Engine.Layers;

namespace OnaPlotter.Engine.Interop;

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
        Detach();
        _id = AttachJs(keys, onKey);
    }

    public void Detach()
    {
        int id = _id;
        _id = 0;
        if (id != 0) DetachJs(id);
    }

    [JSImport("attach", ModuleName)]
    private static partial int AttachJs(string[] keys,
        [JSMarshalAs<JSType.Function<JSType.String, JSType.Boolean>>] Action<string, bool> onKey);

    [JSImport("detach", ModuleName)]
    private static partial void DetachJs(int id);
}
