using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>HTTP client for the server's chart list
/// (<see cref="SignalKUrls.ChartsPath"/>). Surfaces the helm-visible
/// chart catalogue (id, name, format, zoom range, tile URL) so the
/// Settings -&gt; Charts page can list / toggle / order them. Read-only;
/// chart installs happen via the SK admin UI, not here.</summary>
public sealed class ChartApi : IChartApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly VectorBaseMap _vectorBase;
    private readonly ILogger<ChartApi> _logger;

    public ChartApi(HttpClient http, ISignalKBaseUrl baseUrl, VectorBaseMap vectorBase, ILogger<ChartApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _vectorBase = vectorBase;
        _logger = logger;
    }

    public IReadOnlyList<SignalkChart> BuiltIns => [.. BuiltInCharts.All, _vectorBase.Chart];

    public event Action? BuiltInsChanged
    {
        add => _vectorBase.Changed += value;
        remove => _vectorBase.Changed -= value;
    }

    /// <summary>
    /// Returns the helm-visible chart list: the built-in
    /// OSM + OpenSeaMap entries first (synthesised from
    /// <see cref="BuiltInCharts.All"/> with internet tile URLs), the vector
    /// base map, then
    /// every chart published by the SignalK server's charts API. The
    /// built-ins always appear regardless of SK-server reachability so
    /// the helm has a basemap available even on a failed first boot.
    /// An SK-server failure (transport, timeout, non-2xx, malformed
    /// body) is logged and yields just the built-ins; only a caller
    /// cancellation propagates. A chart that cannot be read, or has no tile
    /// address, is left out and the others stay. Every address handed out is
    /// absolute.
    /// </summary>
    public async Task<ChartAnswer> GetAllAsync(CancellationToken ct = default)
    {
        var result = await GetListAsync(SignalKUrls.ChartsPath, ct);
        // Only where the server says that it has no charts there. After a
        // timeout or an error the shorter v1 list could take charts off the page.
        if (result.StatusCode == 404 || result is { Success: true, Value: null or { Count: 0 } })
            result = await GetListAsync(SignalKUrls.ChartsV1Path, ct);

        // Built-ins go first: charts switched on together are drawn in this
        // order from the lowest up, and a basemap belongs under the others.
        // Read after the answer: they may have changed during the wait.
        var builtIns = BuiltIns;
        // A 404 says that the server has no charts, as an empty list does.
        var charts = new ChartAnswer { Failed = !result.Success && result.StatusCode != 404 };
        charts.AddRange(builtIns);
        if (!result.Success)
        {
            // SK server unreachable / non-2xx / malformed: the helm
            // still gets the built-in basemaps from the prefix above.
            // Failing the whole call would erase that fallback, which
            // is the point of having client-side basemaps at all.
            // Transport + parse failures are already logged by
            // ResourceHttp; a status failure is logged here.
            if (result.StatusCode is int status)
                _logger.LogWarning("Chart list GET returned HTTP {Status}; showing built-in charts only", status);
            return charts;
        }
        if (result.Value is null) return charts;

        // Each id is listed once, and a built-in owns its own: a server chart
        // under it could pass for the basemap the helm switched on.
        var listed = new HashSet<string>(charts.Select(c => c.Identifier), StringComparer.Ordinal);
        foreach (var (key, entry) in result.Value)
        {
            if (Read(key, entry) is not { } chart) continue;
            if (!listed.Add(chart.Identifier))
            {
                _logger.LogWarning("Chart list: ignoring server chart {Key}, its id {Id} is taken", key, chart.Identifier);
                continue;
            }
            charts.Add(chart);
        }
        return charts;
    }

    private Task<ApiResult<Dictionary<string, JsonElement>>> GetListAsync(string path, CancellationToken ct) =>
        ResourceHttp.GetJsonAsync(
            _http, _baseUrl.Combine(path), _logger, SignalkJsonContext.Default.DictionaryStringJsonElement, ct);

    // One chart that cannot be read must not hide the others.
    public SignalkChart? Read(string key, JsonElement entry)
    {
        try
        {
            if (entry.Deserialize(SignalkWebJsonContext.Default.SignalkChart) is { } chart)
            {
                if (string.IsNullOrEmpty(chart.Identifier)) chart.Identifier = key;
                // The helm must be able to tell its row from the others.
                if (string.IsNullOrEmpty(chart.Name)) chart.Name = chart.Identifier;
                if (chart.GetTileUrl() is not { Length: > 0 } tileUrl) return null;
                chart.TilemapUrl = Absolute(tileUrl);
                return chart;
            }
            _logger.LogWarning("Chart list: ignoring server chart {Key}, it is empty", key);
        }
        catch (Exception ex) when (ResourceHttp.IsMalformed(ex))
        {
            _logger.LogWarning(ex, "Chart list: ignoring server chart {Key}: {Reason}", key, ex.Message);
        }
        return null;
    }

    // "/charts/{z}/{x}/{y}" and "charts/{z}/{x}/{y}" are the server's own.
    private string Absolute(string tileUrl) =>
        tileUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || tileUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? tileUrl
            : _baseUrl.Combine("/" + tileUrl.TrimStart('/'));
}
