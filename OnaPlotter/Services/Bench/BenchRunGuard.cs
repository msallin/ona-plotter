namespace OnaPlotter.Services.Bench;

/// <summary>
/// Remembers, across page loads, that a bench run is in progress, so the
/// next run can say the previous one never finished: the page was
/// reloaded or killed under it (on the iPad, a jetsam kill during a
/// soak, which the soak row counts). A run that ends, fails or is left by
/// navigating away clears the mark.
/// </summary>
public sealed class BenchRunGuard
{
    public const string StorageKey = "bench.runInProgress.v1";

    private readonly IKeyValueStore _store;
    private readonly TimeProvider _time;

    public BenchRunGuard(IKeyValueStore store, TimeProvider time)
    {
        _store = store;
        _time = time;
    }

    /// <summary>Marks a run as started now and returns when the previous
    /// unfinished run started, or null. A mark that does not parse is
    /// treated as none.</summary>
    public async Task<DateTimeOffset?> BeginAsync()
    {
        var previous = await _store.GetAsync(StorageKey);
        await _store.SetAsync(StorageKey, _time.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        return DateTimeOffset.TryParse(previous, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var started)
            ? started
            : null;
    }

    public Task EndAsync() => _store.RemoveAsync(StorageKey);
}
