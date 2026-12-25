using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>Lists the paths the server has for the own vessel, for the
/// Paths page. Empty when the read fails.</summary>
public sealed class PathApi : IPathApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly ILogger<PathApi> _logger;

    public PathApi(HttpClient http, ISignalKBaseUrl baseUrl, ILogger<PathApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _logger = logger;
    }

    public async Task<List<string>> GetAvailablePathsAsync(CancellationToken ct = default)
    {
        var url = _baseUrl.Combine(SignalKUrls.SelfVesselPath);
        var result = await ResourceHttp.GetJsonAsync(
            _http, url, _logger, static root => root.FlattenSignalKPaths(), ct);
        return result.Success && result.Value is not null ? result.Value : [];
    }
}
