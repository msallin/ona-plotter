using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.JSInterop;

namespace OnaPlotter.Services.Js;

/// <summary>
/// Imports the app's JavaScript modules. The browser remembers an import
/// that failed for as long as the page lives and fails the next one of the
/// same URL without asking the server. After a failure the module is
/// therefore asked for under a URL of its own, <c>path#1</c>, then
/// <c>path#2</c>: another module to the browser, the same file to the server
/// and the service worker.
/// </summary>
/// <remarks>
/// Everyone importing a path goes by the same count and so gets the same
/// module. What the module itself imports keeps its URL: an entry whose own
/// import failed stays failed until the page is loaded again.
/// </remarks>
public static class ModuleImports
{
    // Per runtime, which is per page load: failed imports by path.
    private static readonly ConditionalWeakTable<IJSRuntime, Dictionary<string, int>> s_failures = [];

    /// <summary>Imports the module at <paramref name="path"/>. Failures reach
    /// the caller, whose next call asks the server again.</summary>
    public static async Task<IJSObjectReference> ImportModuleAsync(
        this IJSRuntime js, string path, CancellationToken ct = default)
    {
        var failures = s_failures.GetOrCreateValue(js);
        int failed = failures.GetValueOrDefault(path);
        string url = failed == 0 ? path : string.Create(CultureInfo.InvariantCulture, $"{path}#{failed}");
        try
        {
            return await js.InvokeAsync<IJSObjectReference>("import", ct, url);
        }
        catch (JSDisconnectedException) { throw; }
        catch (JSException)
        {
            // Set, not raised: callers that waited for the same URL saw one failure.
            failures[path] = failed + 1;
            throw;
        }
    }
}
