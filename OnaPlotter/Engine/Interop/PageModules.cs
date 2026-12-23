using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// Imports the GL chart's small page modules, those that work on the page
/// around the canvas and that C# loads on their own, outside the renderer's
/// bundle: once per app each, at the page's base URL. One that failed is
/// asked for again by the next caller, so by the next chart
/// (<see cref="ModuleImport"/>).
/// </summary>
[SupportedOSPlatform("browser")]
internal static class PageModules
{
    private static readonly Dictionary<string, Task> s_imports = new(StringComparer.Ordinal);

    /// <summary>Completes when module <paramref name="name"/> at
    /// <paramref name="path"/> (below the app base) is imported.</summary>
    public static Task Import(string name, string path)
    {
        if (!s_imports.TryGetValue(name, out var import) || import.IsFaulted)
        {
            import = Load(name, path);
            s_imports[name] = import;
        }
        return import;
    }

    /// <summary>Imports module <paramref name="name"/> and then runs
    /// <paramref name="ready"/>, for a caller that starts the load and goes
    /// on without it: a failure of either is logged ("[map]
    /// <paramref name="what"/> failed to start") and not thrown.
    /// <paramref name="ready"/> may run after its owner was disposed.</summary>
    public static async Task Start(string name, string path, ILogger logger, string what, Action? ready = null)
    {
        try
        {
            await Import(name, path);
            ready?.Invoke();
        }
        catch (Exception ex)
        {
            logger.LogHandledError($"[map] {what} failed to start", ex);
        }
    }

    /// <summary>Whether module <paramref name="name"/> is imported.</summary>
    public static bool IsLoaded(string name) => s_imports.TryGetValue(name, out var import) && import.IsCompletedSuccessfully;

    private static async Task Load(string name, string path)
    {
        using var document = JSHost.GlobalThis.GetPropertyAsJSObject("document")
            ?? throw new InvalidOperationException("no document to load the page module into");
        string baseUri = document.GetPropertyAsString("baseURI") ?? throw new InvalidOperationException("no base URI");
        await ModuleImport.ImportAsync(name, new Uri(new Uri(baseUri), path).ToString());
    }
}
