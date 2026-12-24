using System.Text.Json.Serialization;
using OnaPlotter.Services.Api;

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
/// <see cref="ChartCatalog.RetrySchedule"/>. Until it was read once it is also fetched on
/// every Signal K connect edge, the usual sign that the network is back. No
/// failure reaches the caller.</para>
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

    /// <summary>The credit OpenFreeMap, OpenMapTiles and OpenStreetMap ask
    /// for.</summary>
    internal const string DefaultAttribution =
        "<a href=\"https://openfreemap.org\" target=\"_blank\" rel=\"noreferrer\">OpenFreeMap</a> "
        + "<a href=\"https://www.openmaptiles.org/\" target=\"_blank\" rel=\"noreferrer\">&copy; OpenMapTiles</a> "
        + "Data from <a href=\"https://www.openstreetmap.org/copyright\" target=\"_blank\" rel=\"noreferrer\">OpenStreetMap</a>";

    private readonly HttpClient _http;
    private readonly IVectorBaseTemplateStore _store;
    private readonly ISignalkClient _link;
    private readonly ILogger<OpenFreeMapSource> _logger;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _disposeCts = new();
    // The fetches running now, and the waits between them.
    private CancellationTokenSource? _session;
    private CancellationToken _stopped;
    private bool _started;
    private bool _disposed;
    private string? _fetched;

    public OpenFreeMapSource(HttpClient http, IVectorBaseTemplateStore store, ISignalkClient link,
        ILogger<OpenFreeMapSource> logger, TimeProvider time)
    {
        _http = http;
        _store = store;
        _link = link;
        _logger = logger;
        _time = time;
    }

    /// <summary>The tile address to use now: the one fetched, else the one
    /// saved, else null.</summary>
    public string? Template => _fetched ?? (IsValidTemplate(_store.SavedTemplate) ? _store.SavedTemplate : null);

    /// <summary>The credit as HTML: the TileJSON's once fetched, else the
    /// one known. The TileJSON's comes from the network, so it is untrusted
    /// (<see cref="Utilities.AttributionSanitizer"/>).</summary>
    public string Attribution { get; private set; } = DefaultAttribution;

    /// <summary><see cref="Template"/> or <see cref="Attribution"/>
    /// changed.</summary>
    public event Action? Changed;

    /// <summary>The run of fetches in progress, or the last, so tests can
    /// await its end.</summary>
    internal Task Session { get; private set; } = Task.CompletedTask;

    /// <summary>Fetches the TileJSON; the task ends with the first answer or
    /// failure, and retries and refreshes go on behind it. Only the first call
    /// does anything.</summary>
    /// <param name="ct">Stops the source.</param>
    public Task StartAsync(CancellationToken ct)
    {
        if (_disposed || _started) return Task.CompletedTask;
        _started = true;
        _stopped = ct;
        _link.OnConnectionChanged += HandleConnectionChanged;
        return BeginSession();
    }

    /// <summary>Fetches the TileJSON now instead of when it is next due, for
    /// a sign that the address is out of date or the network is back.
    /// Nothing before the start and after the end.</summary>
    public void Refresh()
    {
        if (_started && !_disposed && !_stopped.IsCancellationRequested) BeginSession();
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
        _link.OnConnectionChanged -= HandleConnectionChanged;
        _disposeCts.Cancel();
        _disposeCts.Dispose();
        _session?.Dispose();
        Changed = null;
    }

    private void HandleConnectionChanged()
    {
        if (_link.IsConnected && _fetched is null) Refresh();
    }

    // Replaces the session; the task ends with its first attempt.
    private Task BeginSession()
    {
        _session?.Cancel();
        _session?.Dispose();
        _session = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, _stopped);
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
                bool retriesSoon = failures > 0 && failures <= ChartCatalog.RetrySchedule.Count;
                await Task.Delay(retriesSoon ? ChartCatalog.RetrySchedule[failures - 1] : RefreshInterval, _time, ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // A newer session, the caller or Dispose took over.
        }
        finally
        {
            firstAttempt.TrySetResult();
        }
    }

    // Whether the TileJSON was read and its address is usable.
    private async Task<bool> FetchAsync(CancellationToken ct)
    {
        // Transport and parse failures are logged by ResourceHttp.
        var result = await ResourceHttp.GetJsonAsync<OpenFreeMapTileJson>(
            _http, TileJsonUrl, _logger, ct, OpenFreeMapJsonContext.Default.Options);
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
        if (!string.IsNullOrWhiteSpace(attribution)) Attribution = attribution;
        if (before != (Template, Attribution)) Changed?.Invoke();
        if (_store.SavedTemplate != template) await _store.SaveTemplateAsync(template);
    }
}

/// <summary>What is read of OpenFreeMap's TileJSON.</summary>
internal sealed record OpenFreeMapTileJson(string[]? Tiles, string? Attribution);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(OpenFreeMapTileJson))]
internal sealed partial class OpenFreeMapJsonContext : JsonSerializerContext;
