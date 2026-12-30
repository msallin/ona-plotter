using System.Globalization;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// Loads the engine's <c>[JSImport]</c> modules, each once for the app: a load
/// under way is shared, a good one is kept, and one that failed is asked for
/// again by the next caller, so by the next chart. The .NET runtime keeps the
/// first import of a module name for good, and the browser that of a URL,
/// failed or not. So each try goes under a name and a URL of its own
/// (<c>url#1</c>, <c>url#2</c>: the same file to the server and the service
/// worker), and the module gets its real name only once it is there.
/// </summary>
/// <remarks>What the module itself imports keeps its URL, so an entry whose
/// own import failed stays failed until the page is loaded again. Not so the
/// published <c>gl/glInterop.js</c>, which hands the fragment on to its
/// bundle (<c>scripts/bundle-interop.mjs</c>); the other modules import
/// none.</remarks>
/// <param name="import">Binds the module at a URL to a name
/// (<see cref="PageModules"/> in the browser).</param>
internal sealed class ModuleLoader(Func<string, string, Task<IDisposable>> import)
{
    private readonly Dictionary<string, Task> _loads = new(StringComparer.Ordinal);
    // Failed imports by module name.
    private readonly Dictionary<string, int> _failed = new(StringComparer.Ordinal);

    /// <summary>Completes when the module at <paramref name="url"/> is bound to
    /// <paramref name="name"/> and <paramref name="connect"/>, which belongs to
    /// the load, is done.</summary>
    public Task Load(string name, string url, Func<Task>? connect = null)
    {
        if (!_loads.TryGetValue(name, out var load) || load is { IsCompleted: true, IsCompletedSuccessfully: false })
            _loads[name] = load = LoadAsync(name, url, connect);
        return load;
    }

    /// <summary>Loads module <paramref name="name"/> and then runs
    /// <paramref name="ready"/>, for a caller that starts the load and goes
    /// on without it: a failure of either is logged ("[map]
    /// <paramref name="what"/> failed to start") and not thrown.
    /// <paramref name="ready"/> may run after its owner was disposed.</summary>
    public async Task Start(string name, string url, ILogger logger, string what, Action? ready = null)
    {
        try
        {
            await Load(name, url);
            ready?.Invoke();
        }
        catch (Exception ex)
        {
            logger.LogHandledError($"[map] {what} failed to start", ex);
        }
    }

    /// <summary>Whether module <paramref name="name"/> is loaded.</summary>
    public bool IsLoaded(string name) => _loads.TryGetValue(name, out var load) && load.IsCompletedSuccessfully;

    private async Task LoadAsync(string name, string url, Func<Task>? connect)
    {
        int failed = _failed.GetValueOrDefault(name);
        string tried = failed == 0 ? url : string.Create(CultureInfo.InvariantCulture, $"{url}#{failed}");
        try
        {
            using var module = await import(string.Create(CultureInfo.InvariantCulture, $"{name}:{failed}"), tried);
        }
        catch
        {
            _failed[name] = failed + 1;
            throw;
        }
        await import(name, tried);
        if (connect is not null) await connect();
    }
}
