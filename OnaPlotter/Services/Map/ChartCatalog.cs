using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Owns the Map page's chart list: fetches it from <see cref="IChartApi"/>
/// on start and on every Signal K connect edge, and retries on
/// <see cref="RetrySchedule"/> while saved charts are missing. The server comes up in stages: the
/// WebSocket accepts before the chart plugins have registered
/// or finished scanning their files, and the list lacks their charts
/// until then, so one fetch on the connect edge can miss some or every
/// chart. A change of the built-ins alone
/// (<see cref="IChartApi.BuiltInsChanged"/>) is taken without a fetch.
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
    /// <summary>Read once: <c>Token</c> throws on a disposed source.</summary>
    private readonly CancellationToken _disposedToken;
    private CancellationTokenSource? _session;
    private bool _started;
    private bool _disposed;
    private bool _warnedRetriesExhausted;
    /// <summary>Sequence of the last fetch sent, and of the newest answer
    /// holding server charts that was taken: an older answer arriving
    /// after it says nothing newer and is dropped.</summary>
    private long _sentSeq;
    private long _heldServerSeq;

    public ChartCatalog(
        IChartApi api, ISignalkClient client, IChartSettings settings,
        TimeProvider time, ILogger<ChartCatalog> logger)
    {
        _api = api;
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
        _disposedToken = _disposeCts.Token;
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
    /// saved: connected, and the saved enabled set or the quick bar names
    /// a server chart the list lacks. A boat without Signal K charts
    /// never retries.
    /// <para>Trade-offs: a device that has saved no chart of a plugin
    /// gets one fetch per connect edge and no retries, so if that fetch
    /// lands while the plugin is still scanning, its
    /// charts show up only after the next connect edge or a reload
    /// (chosen so a boat without Signal K charts never polls). And a
    /// saved chart deleted from the server for good keeps the schedule
    /// running once per connect edge: bounded at five retries, logged as
    /// a warning the first time (saved ids are never pruned, see
    /// <see cref="ChartLayerController"/>).</para>
    /// </summary>
    public static bool NeedsRefetch(
        bool connected, IReadOnlyList<SignalkChart> current,
        IReadOnlySet<string> saved, IReadOnlySet<string> quickBar) =>
        connected && MissesSavedServerCharts(current, saved, quickBar);

    /// <summary>True when the saved set or the quick bar names a server
    /// chart <paramref name="current"/> doesn't list.</summary>
    public static bool MissesSavedServerCharts(
        IReadOnlyList<SignalkChart> current,
        IReadOnlySet<string> saved, IReadOnlySet<string> quickBar)
    {
        var listed = new HashSet<string>(current.Select(c => c.Identifier), StringComparer.Ordinal);
        return saved.Concat(quickBar).Any(id => !BuiltInCharts.IsBuiltIn(id) && !listed.Contains(id));
    }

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
        _api.BuiltInsChanged += HandleBuiltInsChanged;
        BeginSession();
        return _firstLoad.Task;
    }

    /// <summary>A connect edge starts a fresh fetch with a fresh retry
    /// schedule, also with server charts listed: another plugin's may have
    /// been missing. A disconnect edge stops the retries (nothing can
    /// answer).</summary>
    private void HandleConnectionChanged()
    {
        // The page can leave while the client tells the edge to those before us.
        if (_disposed) return;
        // There is a session from the start until Dispose.
        if (!_client.IsConnected) _session!.Cancel();
        else BeginSession();
    }

    // The first list, while it is still out, brings them itself.
    private void HandleBuiltInsChanged()
    {
        if (Charts.Count > 0) Take(_api.BuiltIns);
    }

    /// <summary>Replaces the session. The old source is cancelled before
    /// it is disposed, so its run sees a cancelled token from then on: a
    /// wait it starts later returns cancelled at once (Task.Delay checks
    /// the token before it registers), and nothing registers on the
    /// disposed source.</summary>
    private void BeginSession()
    {
        EndSession();
        _session = new CancellationTokenSource();
        Session = RunSessionAsync(_session.Token);
    }

    private void EndSession()
    {
        _session?.Cancel();
        _session?.Dispose();
        _session = null;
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
        var disposed = _disposedToken;
        try
        {
            await FetchAsync(disposed);
            int retry = 0;
            while (NeedsRefetch(_client.IsConnected, Charts, _settings.EnabledChartIds, _settings.QuickBarChartIds))
            {
                if (retry == RetrySchedule.Count)
                {
                    // Warn once per catalog: on a link that keeps dropping,
                    // every connect edge runs out the same way, so the
                    // repeats go to Debug instead of filling the console.
                    var level = _warnedRetriesExhausted ? LogLevel.Debug : LogLevel.Warning;
                    _warnedRetriesExhausted = true;
                    _logger.Log(level,
                        "Chart list still lacks a saved Signal K chart after {Retries} retries; it stays hidden until the next connection",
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
        long seq = ++_sentSeq;
        var fetched = await _api.GetAllAsync(ct);
        ct.ThrowIfCancellationRequested();
        // Fetches overlap (the boot fetch and a connect edge's): an older
        // server answer must not replace a newer one, which may list a
        // chart the older one predates. A built-ins-only answer is never
        // newer news about the server's charts, so it neither counts nor
        // is dropped here; ChartListMerge keeps it off a server list.
        bool serverAnswer = ChartListMerge.HoldsServerCharts(fetched);
        if (!serverAnswer || seq > _heldServerSeq)
        {
            if (serverAnswer) _heldServerSeq = seq;
            Take(fetched);
            if (serverAnswer && Charts.Count > fetched.Count)
                _logger.LogInformation("Chart list: the server's answer lacks {Ids}; kept until the page is loaded again",
                    string.Join(", ", Charts.Skip(fetched.Count).Select(c => c.Identifier)));
        }
        _firstLoad.TrySetResult();
    }

    private void Take(IReadOnlyList<SignalkChart> answer)
    {
        var next = ChartListMerge.Apply(Charts, answer);
        if (ReferenceEquals(next, Charts)) return;
        Charts = next;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client.OnConnectionChanged -= HandleConnectionChanged;
        _api.BuiltInsChanged -= HandleBuiltInsChanged;
        EndSession();
        // Same cancel-then-dispose order: a fetch in flight was sent with
        // this token and only reads its cancelled state afterwards.
        _disposeCts.Cancel();
        _disposeCts.Dispose();
        Changed = null;
        _firstLoad.TrySetResult();
    }
}
