using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace OnaPlotter.Engine.Interop;

/// <summary>The app's one <see cref="ModuleLoader"/> in the browser. A URL is
/// below the page's base.</summary>
[SupportedOSPlatform("browser")]
internal static class PageModules
{
    public static ModuleLoader Loader { get; } = new(ImportAsync);

    private static async Task<IDisposable> ImportAsync(string name, string url)
    {
        using var document = JSHost.GlobalThis.GetPropertyAsJSObject("document")!;
        var pageBase = new Uri(document.GetPropertyAsString("baseURI")!);
        return await JSHost.ImportAsync(name, new Uri(pageBase, url).AbsoluteUri);
    }
}
