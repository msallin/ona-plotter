using System.Text.Json.Serialization;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Where the vector base map's tiles are. OpenFreeMap puts its build date in
/// the tile address (<c>https://…/planet/20261220_080001_pt/{z}/{x}/{y}.pbf</c>),
/// so the address comes from its TileJSON, whose own does not change:
/// <code>
///   { "tiles": ["https://…/{z}/{x}/{y}.pbf"], "attribution": "…", … }
/// </code>
/// The last good address is saved and used until the TileJSON answers, and
/// for as long as it does not.
///
/// <para>The document is fetched on start and every
/// <see cref="RefreshInterval"/>: a plotter runs for weeks, and an old
/// build's tiles go away. The first failures after an answer are retried on
/// <see cref="ChartCatalog.RetrySchedule"/>, then hourly too, or every
/// <see cref="RetryWithoutAddress"/> while no address is known at all. Until
/// it was read once it is also fetched on Signal K connect edges, the usual
/// sign that the network is back. No failure reaches the caller.</para>
///
/// <para>Threading: as <see cref="ChartCatalog"/>, everything runs on the
/// renderer's context.</para>
/// </summary>
public sealed class OpenFreeMapSource : IDisposable
{
    public const string TileJsonUrl = "https://tiles.openfreemap.org/planet";

    /// <summary>How long an answer is good, the max-age the TileJSON has;
    /// also the wait after the retries ran out.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(1);

    /// <summary>The wait once the retries ran out with no address, fetched or
    /// saved: the map cannot be drawn until the internet is there.</summary>
    public static readonly TimeSpan RetryWithoutAddress = TimeSpan.FromMinutes(1);

    /// <summary><see cref="Refresh"/> fetches at most once in this
    /// time.</summary>
    public static readonly TimeSpan RefreshFloor = TimeSpan.FromMinutes(1);

    private readonly HttpClient _http;
    private readonly IVectorBaseSettings _settings;
    private readonly ISignalkClient _link;
    private readonly ILogger<OpenFreeMapSource> _logger;
    private readonly TimeProvider _time;
    // From the start to the stop; null while stopped.
    private CancellationTokenSource? _run;
    // The fetches running now, and the waits between them.
    private CancellationTokenSource? _session;
    private bool _disposed;
    private string? _fetched;
    // When Refresh last fetched, on the time provider's own clock.
    private long? _refreshedAt;
    // A Refresh asked for too soon waits for the floor to pass.
    private bool _refreshWaits;

    public OpenFreeMapSource(HttpClient http, IVectorBaseSettings settings, ISignalkClient link,
        ILogger<OpenFreeMapSource> logger, TimeProvider time)
    {
        _http = http;
        _settings = settings;
        _link = link;
        _logger = logger;
        _time = time;
    }

    /// <summary>The tile address to use now: the one fetched, else the one
    /// saved, else null.</summary>
    public string? Template =>
        _fetched ?? (IsValidTemplate(_settings.VectorBaseTileUrl) ? _settings.VectorBaseTileUrl : null);

    /// <summary>The credit as HTML, safe to show: the one known, or the
    /// TileJSON's once fetched, which comes from the network and is therefore
    /// plain text (<see cref="AttributionSanitizer"/>).</summary>
    public string Attribution { get; private set; } = BuiltInCharts.VectorBaseAttribution;

    /// <summary><see cref="Template"/> or <see cref="Attribution"/>
    /// changed.</summary>
    public event Action? Changed;

    /// <summary>The run of fetches in progress, or the last, so tests can
    /// await its end.</summary>
    internal Task Session { get; private set; } = Task.CompletedTask;

    /// <summary>Fetches the TileJSON; the task ends with the first answer or
    /// failure, and retries and refreshes go on behind it until
    /// <see cref="Stop"/>. Nothing while it runs already.</summary>
    public Task StartAsync()
    {
        if (_disposed || _run is not null) return Task.CompletedTask;
        _run = new CancellationTokenSource();
        _link.OnConnectionChanged += HandleConnectionChanged;
        return BeginSession(_run);
    }

    /// <summary>Asks for nothing more, a fetch in flight included, until the
    /// next start. The address stays known.</summary>
    public void Stop()
    {
        if (_run is null) return;
        _link.OnConnectionChanged -= HandleConnectionChanged;
        _run.Cancel();
        _run.Dispose();
        _run = null;
        _refreshWaits = false;
    }

    /// <summary>Fetches the TileJSON now instead of when it is next due, for
    /// a sign that the address is out of date or the network is back. Asked
    /// again within <see cref="RefreshFloor"/>, it does so once that is over.
    /// Nothing while stopped.</summary>
    public void Refresh()
    {
        if (_run is null || _refreshWaits) return;
        var wait = _refreshedAt is { } at ? RefreshFloor - _time.GetElapsedTime(at) : TimeSpan.Zero;
        if (wait <= TimeSpan.Zero) RefreshNow(_run);
        else _ = RefreshAfterAsync(wait, _run);
    }

    private async Task RefreshAfterAsync(TimeSpan wait, CancellationTokenSource run)
    {
        _refreshWaits = true;
        try
        {
            await Task.Delay(wait, _time, run.Token);
        }
        catch (OperationCanceledException)
        {
            return;   // Stopped, which forgot the refresh too.
        }
        _refreshWaits = false;
        RefreshNow(run);
    }

    private void RefreshNow(CancellationTokenSource run)
    {
        _refreshedAt = _time.GetTimestamp();
        BeginSession(run);
    }

    /// <summary>An address is accepted when it is an https URL with the
    /// places for a tile's zoom, column and row.</summary>
    public static bool IsValidTemplate(string? template) =>
        template is not null
        && Uri.TryCreate(template, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && template.Contains("{z}", StringComparison.Ordinal)
        && template.Contains("{x}", StringComparison.Ordinal)
        && template.Contains("{y}", StringComparison.Ordinal);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _session?.Dispose();
        Changed = null;
    }

    private void HandleConnectionChanged()
    {
        if (_link.IsConnected && _fetched is null) Refresh();
    }

    // Replaces the session; the task ends with its first attempt.
    private Task BeginSession(CancellationTokenSource run)
    {
        _session?.Cancel();
        _session?.Dispose();
        _session = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
        var firstAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Session = RunSessionAsync(firstAttempt, _session.Token);
        return firstAttempt.Task;
    }

    private async Task RunSessionAsync(TaskCompletionSource firstAttempt, CancellationToken ct)
    {
        try
        {
            for (int failures = 0; ;)
            {
                bool read = false;
                try
                {
                    read = await FetchAsync(ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // Nothing known to throw, but the refreshes must outlive it.
                    _logger.LogError(ex, "The vector base map's TileJSON could not be fetched");
                }
                failures = read ? 0 : failures + 1;
                firstAttempt.TrySetResult();
                await Task.Delay(WaitAfter(failures), _time, ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // A newer session took over, or it was stopped.
        }
        finally
        {
            firstAttempt.TrySetResult();
        }
    }

    // The wait after that many failures in a row.
    private TimeSpan WaitAfter(int failures) =>
        failures == 0 ? RefreshInterval
        : failures <= ChartCatalog.RetrySchedule.Count ? ChartCatalog.RetrySchedule[failures - 1]
        : Template is null ? RetryWithoutAddress
        : RefreshInterval;

    // Whether the TileJSON was read and its address is usable.
    private async Task<bool> FetchAsync(CancellationToken ct)
    {
        // Transport and parse failures are logged by ResourceHttp.
        // Asked past the browser's cache, which may hold an answer as old as
        // the refresh interval.
        var result = await ResourceHttp.GetJsonAsync<OpenFreeMapTileJson>(
            _http, TileJsonUrl, _logger, ct, OpenFreeMapJsonContext.Default.Options, revalidate: true);
        ct.ThrowIfCancellationRequested();
        if (!result.Success)
        {
            if (result.StatusCode is int status) _logger.LogWarning("The vector base map's TileJSON answered HTTP {Status}", status);
            return false;
        }
        string? template = result.Value?.Tiles is { Length: > 0 } tiles ? tiles[0] : null;
        if (!IsValidTemplate(template))
        {
            _logger.LogWarning("The vector base map's TileJSON has no usable tile address: {Template}", template);
            return false;
        }
        try
        {
            await TakeOverAsync(template!, result.Value!.Attribution);
        }
        catch (Exception ex)
        {
            // A subscriber or the store: the address is used all the same.
            _logger.LogError(ex, "The vector base map's tile address could not be taken over");
        }
        return true;
    }

    private async Task TakeOverAsync(string template, string? attribution)
    {
        var before = (Template, Attribution);
        _fetched = template;
        if (!string.IsNullOrWhiteSpace(attribution))
            Attribution = AttributionSanitizer.Sanitize(attribution, trusted: false);
        if (before != (Template, Attribution)) Changed?.Invoke();
        if (_settings.VectorBaseTileUrl != template) await _settings.SetVectorBaseTileUrlAsync(template);
    }
}

/// <summary>What is read of OpenFreeMap's TileJSON.</summary>
internal sealed record OpenFreeMapTileJson(string[]? Tiles, string? Attribution);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(OpenFreeMapTileJson))]
internal sealed partial class OpenFreeMapJsonContext : JsonSerializerContext;
