namespace OnaPlotter.Services.Resources;

/// <summary>How old a list may be that somebody asks for.</summary>
internal enum ListAge
{
    /// <summary>One that is being read will do.</summary>
    Running,

    /// <summary>One read since the attempt to connect began that made the link.</summary>
    OfThisLink,

    /// <summary>It is read from now on.</summary>
    Anew,
}

/// <summary>
/// Reads the server's list of one resource type into its cache, one read at a
/// time. Each type has its own, so a slow or failing list holds back no other.
/// Not thread-safe, like the cache.
/// </summary>
/// <param name="label">The type as the server names it, "routes".</param>
/// <param name="failedLoads">Has <paramref name="label"/> while the last read
/// failed.</param>
/// <param name="onFailedLoadsUpdated">Called with <paramref name="label"/>
/// after each read that failed, and when one takes it out of
/// <paramref name="failedLoads"/>. Must not throw.</param>
/// <param name="linkAttempt"><see cref="ISignalkClient.LinkAttempt"/> now.</param>
/// <param name="onReRead">Called after each read that
/// <see cref="RequestReRead"/> asked for, also one that failed.</param>
internal sealed class ResourceListReader<T>(
    string label,
    ResourceTypeCache<T> cache,
    Func<CancellationToken, Task<Api.ResourceList<T>>> fetch,
    Func<T, string?> idSelector,
    HashSet<string> failedLoads,
    Action<string> onFailedLoadsUpdated,
    Func<int> linkAttempt,
    Action onReRead,
    ILogger logger,
    TimeProvider time) : IAsyncDisposable where T : class
{
    // A source may send a delta that cannot be applied every second, and a
    // server that fails gets no request more often either.
    private static readonly TimeSpan s_reReadPause = TimeSpan.FromMinutes(1);

    private readonly CancellationTokenSource _disposed = new();
    private Task<ResourceTypeCache<T>.ReplaceCounts>? _running;
    private Task<ResourceTypeCache<T>.ReplaceCounts>? _queued;
    private int? _attemptAtRead;
    private Task? _reRead;
    private long? _reReadAt;
    private bool _isReReadDue;
    private bool _isReReading;

    public ResourceTypeCache<T> Cache => cache;

    /// <summary>Whether a read has succeeded: without one the cache has only
    /// what deltas brought.</summary>
    public bool HasBeenRead { get; private set; }

    /// <summary>Completes once a read has succeeded or the last one failed;
    /// one that runs already will do.</summary>
    public Task ReadOnceAsync() =>
        HasBeenRead ? Task.CompletedTask
        : _running is { IsCompleted: false } running ? running
        : failedLoads.Contains(label) ? Task.CompletedTask
        : ReadAsync();

    /// <summary>The list, not older than <paramref name="age"/>.</summary>
    public Task<ResourceTypeCache<T>.ReplaceCounts> ReadAsync(ListAge age) => age switch
    {
        ListAge.Running => ReadAsync(),
        ListAge.OfThisLink => ReadForLinkAsync(),
        ListAge.Anew => ReadAnewAsync(),
    };

    /// <summary>The list as a read brings it that starts now, or runs
    /// already. When the list cannot be read the cache stays as it is, and it
    /// is read again a minute later.</summary>
    private Task<ResourceTypeCache<T>.ReplaceCounts> ReadAsync() =>
        _running is { IsCompleted: false } running ? running
        : _disposed.IsCancellationRequested ? Task.FromResult(default(ResourceTypeCache<T>.ReplaceCounts))
        : _running = ReadCoreAsync();

    /// <summary>The list as a read brings it that starts now or later: one
    /// that runs already may have what was there before.</summary>
    private Task<ResourceTypeCache<T>.ReplaceCounts> ReadAnewAsync() =>
        _running is { IsCompleted: false } running ? _queued ??= ReadAfterAsync(running) : ReadAsync();

    /// <summary>The list for a link that has just connected. One read since
    /// that attempt began will do, unless it failed: the same server answered
    /// it, and that repeats on subscribing every change since its start. An
    /// older one is read anew.</summary>
    private async Task<ResourceTypeCache<T>.ReplaceCounts> ReadForLinkAsync()
    {
        if (_attemptAtRead != linkAttempt()) return await ReadAnewAsync();
        var counts = _running is { IsCompleted: false } running ? await running : default;
        return failedLoads.Contains(label) ? await ReadAsync() : counts;
    }

    private async Task<ResourceTypeCache<T>.ReplaceCounts> ReadAfterAsync(Task running)
    {
        // What it threw is its caller's.
        await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        _queued = null;
        // One that somebody else has started since is new enough.
        return await ReadAsync();
    }

    private async Task<ResourceTypeCache<T>.ReplaceCounts> ReadCoreAsync()
    {
        // This read is as good as the one that was asked for before it.
        _isReReadDue = false;
        _attemptAtRead = linkAttempt();
        cache.BeginRefresh();
        try
        {
            var list = await fetch(_disposed.Token);
            var counts = cache.Replace(list, idSelector, list.Unusable);
            HasBeenRead = true;
            if (failedLoads.Remove(label)) onFailedLoadsUpdated(label);
            if (counts.IsUncertain) RequestReRead();
            return counts;
        }
        catch (Exception ex)
        {
            cache.AbandonRefresh();
            if (!_disposed.IsCancellationRequested)
            {
                if (failedLoads.Add(label))
                {
                    logger.LogWarning(ex, "[resources] {Label} REST fetch failed, trying again every minute", label);
                }
                else
                {
                    logger.LogDebug("[resources] {Label} REST fetch still fails: {Message}", label, ex.Message);
                }
                onFailedLoadsUpdated(label);
                // Counted from here: a server that is down answers no sooner.
                _reReadAt = time.GetTimestamp();
                RequestReRead();
            }
            return default;
        }
    }

    /// <summary>Has the list read again, for a delta that could not be applied
    /// to what is here or a read that failed: at most once a minute, and until
    /// one succeeds.</summary>
    public void RequestReRead()
    {
        _isReReadDue = true;
        if (!_isReReading) _reRead = ReReadAsync();
    }

    /// <summary>What <see cref="RequestReRead"/> started, or null when nothing
    /// of it runs or waits.</summary>
    public Task? ReRead => _reRead is { IsCompleted: false } running ? running : null;

    private async Task ReReadAsync()
    {
        _isReReading = true;
        while (_isReReadDue && !_disposed.IsCancellationRequested)
        {
            try
            {
                if (_reReadAt is { } last && s_reReadPause - time.GetElapsedTime(last) is { Ticks: > 0 } wait)
                {
                    await Task.Delay(wait, time, _disposed.Token);
                    // Another read may have done it by now, or failed.
                    continue;
                }
                _reReadAt = time.GetTimestamp();
                await ReadAnewAsync();
                if (!_disposed.IsCancellationRequested) onReRead();
            }
            catch (Exception ex)
            {
                // The end of the wait on dispose is no fault.
                if (_disposed.IsCancellationRequested) break;
                logger.LogWarning(ex, "[resources] {Label} could not be read again, trying again in a minute", label);
                _isReReadDue = true;
            }
        }
        _isReReading = false;
    }

    /// <summary>Ends what runs and starts nothing more.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed.IsCancellationRequested) return;
        _disposed.Cancel();
        // None of them throws.
        await Task.WhenAll(ReRead ?? Task.CompletedTask, _queued ?? Task.CompletedTask, _running ?? Task.CompletedTask);
        _disposed.Dispose();
    }
}
