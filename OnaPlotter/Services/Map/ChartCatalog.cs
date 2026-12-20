using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Owns the Map page's chart list: fetches it from <see cref="IChartApi"/>
/// on start and on every Signal K connect edge while it holds only the
/// built-ins, and retries on <see cref="RetrySchedule"/> while saved
/// charts are still missing. The server comes up in stages: the
/// WebSocket accepts before the charts plugin has registered its routes
/// or finished scanning its MBTiles, and the chart list reads empty
/// until then, so one fetch on the connect edge can still miss every
/// chart.
///
/// <para>Raises <see cref="Changed"/> when <see cref="Charts"/> changes;
/// <see cref="ChartListMerge.Apply"/> decides which answer is kept.
/// Owned by one page: <see cref="Dispose"/> unsubscribes, cancels the
/// fetch in flight (nothing is applied after it) and leaves a later
/// <see cref="StartAsync"/> inert, so a page torn down mid-load can't
/// leave a subscription behind.</para>
///
/// <para>Threading: Blazor WASM is single-threaded; the connection edge
/// and the fetch continuations all run on the renderer's context.</para>
/// </summary>
public sealed class ChartCatalog : IDisposable
{
    /// <summary>Waits between retries after a fetch that left saved
    /// charts missing: five retries over about a minute, which covers
    /// the charts plugin's MBTiles scan on a Pi.</summary>
    public static readonly IReadOnlyList<TimeSpan> RetrySchedule =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(20),
        TimeSpan.FromSeconds(30),
    ];

    private readonly IChartApi _api;
    private readonly ISignalkClient _client;
    private readonly IChartSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<ChartCatalog> _logger;
    private readonly TaskCompletionSource _firstLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _disposeCts = new();
    private CancellationTokenSource? _session;
    private bool _started;
    private bool _disposed;

    public ChartCatalog(
        IChartApi api, ISignalkClient client, IChartSettings settings,
        TimeProvider time, ILogger<ChartCatalog> logger)
    {
        _api = api;
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    /// <summary>The chart list: the built-ins first, then the server's
    /// charts. Empty until the first fetch answers.</summary>
    public IReadOnlyList<SignalkChart> Charts { get; private set; } = [];

    /// <summary>Raised after <see cref="Charts"/> changed.</summary>
    public event Action? Changed;

    /// <summary>The fetch-and-retry run in progress (or the last one),
    /// so tests can await it.</summary>
    internal Task Session { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// True while a re-fetch can still bring back something the helm
    /// saved: connected, the list holds only the built-ins, and the
    /// saved enabled set or the quick bar names a server chart. A boat
    /// without Signal K charts never retries.
    /// </summary>
    public static bool NeedsRefetch(
        bool connected, IReadOnlyList<SignalkChart> current,
        IReadOnlySet<string> saved, IReadOnlySet<string> quickBar) =>
        connected
        && !ChartListMerge.HoldsServerCharts(current)
        && (saved.Any(IsServerId) || quickBar.Any(IsServerId));

    private static bool IsServerId(string id) => !BuiltInCharts.IsBuiltIn(id);

    /// <summary>
    /// Subscribes to connection edges and fetches the list. The task
    /// completes once a first list is held (or the catalog is disposed);
    /// retries carry on in the background. A no-op after
    /// <see cref="Dispose"/> or a second call.
    /// </summary>
    public Task StartAsync()
    {
        if (_disposed || _started) return _firstLoad.Task;
        _started = true;
        _client.OnConnectionChanged += HandleConnectionChanged;
        BeginSession();
        return _firstLoad.Task;
    }

    /// <summary>A connect edge starts a fresh fetch with a fresh retry
    /// schedule unless the server's charts are already listed; a
    /// disconnect edge stops the retries (nothing can answer).</summary>
    private void HandleConnectionChanged()
    {
        if (_disposed) return;
        if (!_client.IsConnected) _session?.Cancel();
        else if (!ChartListMerge.HoldsServerCharts(Charts)) BeginSession();
    }

    private void BeginSession()
    {
        _session?.Cancel();
        _session = new CancellationTokenSource();
        Session = RunSessionAsync(_session.Token);
    }

    /// <summary>
    /// One fetch, then the retries. An edge cancels only the waits
    /// (<paramref name="retries"/>): a fetch already sent still lands,
    /// which <see cref="ChartListMerge.Apply"/> makes harmless, and the
    /// first load can't be lost to a connection blip while the page
    /// waits on it. Only <see cref="Dispose"/> cancels a fetch.
    /// </summary>
    private async Task RunSessionAsync(CancellationToken retries)
    {
        var disposed = _disposeCts.Token;
        try
        {
            await FetchAsync(disposed);
            int retry = 0;
            while (NeedsRefetch(_client.IsConnected, Charts, _settings.EnabledChartIds, _settings.QuickBarChartIds))
            {
                if (retry == RetrySchedule.Count)
                {
                    _logger.LogWarning(
                        "Chart list still holds only the built-ins after {Retries} retries; saved Signal K charts stay hidden until the next connection",
                        retry);
                    return;
                }
                await Task.Delay(RetrySchedule[retry++], _time, retries);
                await FetchAsync(disposed);
            }
        }
        catch (OperationCanceledException) when (retries.IsCancellationRequested || disposed.IsCancellationRequested)
        {
            // A newer edge, a disconnect or Dispose took over.
        }
        catch (Exception ex)
        {
            // IChartApi only throws on cancellation; anything else is a
            // bug. Log it and release a page waiting on the first load.
            _logger.LogError(ex, "Chart list fetch failed");
            _firstLoad.TrySetResult();
        }
    }

    private async Task FetchAsync(CancellationToken ct)
    {
        var fetched = await _api.GetAllAsync(ct);
        ct.ThrowIfCancellationRequested();
        var next = ChartListMerge.Apply(Charts, fetched);
        if (!ReferenceEquals(next, Charts))
        {
            Charts = next;
            Changed?.Invoke();
        }
        _firstLoad.TrySetResult();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client.OnConnectionChanged -= HandleConnectionChanged;
        _session?.Cancel();
        _disposeCts.Cancel();
        Changed = null;
        _firstLoad.TrySetResult();
    }
}
