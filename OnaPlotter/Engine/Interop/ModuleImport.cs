using System.Globalization;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// Imports a <c>[JSImport]</c> module so that one that failed can be asked
/// for again. The .NET runtime keeps the first import of a module name for
/// good, and the browser that of a URL, failed or not. So each try goes
/// under a name and a URL of its own (<c>url#1</c>, <c>url#2</c>: the same
/// file to the server and the service worker), and the module gets its real
/// name only once it is there.
/// </summary>
/// <remarks>What the module itself imports keeps its URL, so an entry whose
/// own import failed stays failed until the page is loaded again. Not so the
/// published <c>gl/glInterop.js</c>, which hands the fragment on to its
/// bundle (<c>scripts/bundle-interop.mjs</c>); without its
/// <c>keyboardShortcuts.js</c>, <c>glKeyboard.js</c> leaves the chart without
/// shortcuts till then.</remarks>
[SupportedOSPlatform("browser")]
internal static class ModuleImport
{
    // Failed tries by module name.
    private static readonly Dictionary<string, int> s_failed = new(StringComparer.Ordinal);

    /// <summary>Completes when the module at the absolute
    /// <paramref name="url"/> is bound to <paramref name="name"/>. Throws a
    /// <see cref="JSException"/> when it does not load; the next call asks
    /// the server again.</summary>
    public static async Task ImportAsync(string name, string url)
    {
        int failed = s_failed.GetValueOrDefault(name);
        string tried = failed == 0 ? url : string.Create(CultureInfo.InvariantCulture, $"{url}#{failed}");
        try
        {
            using var module = await JSHost.ImportAsync(string.Create(CultureInfo.InvariantCulture, $"{name}:{failed}"), tried);
        }
        catch (JSException)
        {
            // Set, not raised: callers that waited for the same try saw one failure.
            s_failed[name] = failed + 1;
            throw;
        }
        await JSHost.ImportAsync(name, tried);
    }
}
