using Microsoft.JSInterop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Services;

/// <summary>
/// The page side of the service worker's update flow, over
/// <c>wwwroot/js/platform/swUpdate.js</c>. A new build's worker installs in
/// the background and waits; <see cref="UpdateReady"/> turns true once it
/// does, and the layout's "Update ready" chip calls
/// <see cref="ApplyUpdateAsync"/>, which lets it take over and reloads
/// this page into the new build. Nothing reloads without the helm's tap:
/// otherwise the update applies at the next launch. At start it also asks
/// the browser to keep the offline caches under storage pressure
/// (<see cref="StoragePersistence"/>), and on request it has the worker
/// forget the chart tiles (<see cref="ClearTilesAsync"/>).
/// </summary>
public sealed class AppUpdateService : IAsyncDisposable
{
    /// <summary>The module's path, for <see cref="ModuleImports.ImportModuleAsync"/>.</summary>
    public const string ModulePath = "./js/platform/swUpdate.js";

    private readonly IJSRuntime _js;
    private readonly ILogger<AppUpdateService> _logger;
    private IJSObjectReference? _module;
    private DotNetObjectReference<AppUpdateService>? _selfRef;

    public AppUpdateService(IJSRuntime js, ILogger<AppUpdateService> logger)
    {
        _js = js;
        _logger = logger;
    }

    /// <summary>True when the page runs under a service worker; without
    /// one a reload fetches the host's build directly.</summary>
    public bool HasServiceWorker { get; private set; }

    /// <summary>True when that worker also answers this page's requests, and
    /// so keeps the chart tiles. A page's first visit, before the worker was
    /// installed, runs without it.</summary>
    public bool KeepsTiles { get; private set; }

    /// <summary>True once a new build is installed and waiting to take
    /// over. Sticky for the page's lifetime: the build stays waiting
    /// until it takes over, which reloads the page.</summary>
    public bool UpdateReady { get; private set; }

    /// <summary>Whether the browser keeps this origin's storage (the build
    /// cache the app boots from offline, the chart tiles) under storage
    /// pressure. <see cref="StoragePersistence.Unknown"/> until
    /// <see cref="StartAsync"/> has asked.</summary>
    public StoragePersistence StoragePersistence { get; private set; }

    /// <summary>Why the last install of a new build failed, as the worker
    /// reported it ("QuotaExceededError" when storage is full, otherwise
    /// a download error); null when none failed or a later install
    /// succeeded. A download error is retried by later update checks,
    /// storage full at the next launch.</summary>
    public string? InstallFailure { get; private set; }

    /// <summary>Fires when <see cref="UpdateReady"/> turns true,
    /// <see cref="StoragePersistence"/> and <see cref="KeepsTiles"/> are known
    /// or an install fails. May be raised from a JS callback.</summary>
    public event Action? OnChanged;

    /// <summary>Starts watching for a waiting build; a second call after a
    /// successful start is a no-op. When the module or the watch fails (an
    /// import that WebKit aborts on a dropped link) the page keeps working,
    /// with reloads as the only update path.</summary>
    public async Task StartAsync()
    {
        if (_module is not null) return;
        try
        {
            _module = await _js.ImportModuleAsync(ModulePath);
            _selfRef ??= DotNetObjectReference.Create(this);
            HasServiceWorker = await _module.InvokeAsync<bool>(
                "watchForUpdate", _selfRef, nameof(OnUpdateReady), nameof(OnInstallFailed));
            KeepsTiles = await _module.InvokeAsync<bool>("isControlled");
            await RequestPersistentStorageAsync(_module);
            OnChanged?.Invoke();
        }
        catch (JSDisconnectedException) { }
        catch (JSException ex)
        {
            _logger.LogWarning(ex, "[update] service worker update watch unavailable");
            await _module.DisposeQuietlyAsync();
            _module = null;
        }
    }

    // On its own: its failure says nothing about the update watch.
    private async Task RequestPersistentStorageAsync(IJSObjectReference module)
    {
        try
        {
            StoragePersistence = ParsePersistence(await module.InvokeAsync<string>("requestPersistentStorage"));
            _logger.LogInformation("[storage] persistent storage: {Persistence}", StoragePersistence);
        }
        catch (JSException ex)
        {
            _logger.LogWarning(ex, "[storage] asking for persistent storage failed");
        }
    }

    /// <summary>Maps swUpdate.js's answer:
    /// "persistent" -> Persistent, "best-effort" -> BestEffort,
    /// "unsupported" or anything else -> Unsupported.</summary>
    internal static StoragePersistence ParsePersistence(string? answer) => answer switch
    {
        "persistent" => StoragePersistence.Persistent,
        "best-effort" => StoragePersistence.BestEffort,
        _ => StoragePersistence.Unsupported,
    };

    /// <summary>Called from JS when a new build is waiting.</summary>
    [JSInvokable]
    public void OnUpdateReady()
    {
        if (UpdateReady) return;
        UpdateReady = true;
        InstallFailure = null;
        OnChanged?.Invoke();
    }

    /// <summary>Called from JS when a worker reports a failed install.</summary>
    [JSInvokable]
    public void OnInstallFailed(string reason)
    {
        InstallFailure = reason;
        _logger.LogWarning("[update] installing the new build failed: {Reason}", reason);
        OnChanged?.Invoke();
    }

    /// <summary>One update check, on every <see cref="UpdateChecker"/>
    /// tick: reports a build that started waiting, and while the host has
    /// a new build (<paramref name="newBuild"/>, its hash; null for none) and
    /// none is waiting, asks the browser to fetch the new worker. A failed or
    /// interrupted install is retried so too, ever more rarely, as each try
    /// downloads again.</summary>
    public async Task PollAsync(string? newBuild)
    {
        try { await _module.InvokeVoidQuietAsync("poll", newBuild); }
        catch (JSException ex)
        {
            _logger.LogWarning(ex, "[update] the update check failed");
        }
    }

    /// <summary>Lets the waiting build take over and reloads this page into
    /// it. False when no build is waiting (or the module is missing), so
    /// the caller can fall back to a plain reload.</summary>
    public Task<bool> ApplyUpdateAsync() => AskWorkerAsync("applyUpdate");

    /// <summary>Has the worker delete the stored chart tiles, so that each is
    /// fetched from the server when it is next needed. False when no worker
    /// was asked.</summary>
    public Task<bool> ClearTilesAsync() => AskWorkerAsync("clearTiles");

    private async Task<bool> AskWorkerAsync(string function)
    {
        if (_module is null) return false;
        try { return await _module.InvokeAsync<bool>(function); }
        catch (JSDisconnectedException) { return false; }
        catch (JSException ex)
        {
            _logger.LogWarning(ex, "[update] {Function} failed", function);
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        // JS stops calling back before the reference goes away.
        await _module.InvokeVoidQuietAsync("stopWatching");
        await _module.DisposeQuietlyAsync();
        _module = null;
        _selfRef?.Dispose();
        _selfRef = null;
    }
}
