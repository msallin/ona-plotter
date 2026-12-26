namespace OnaPlotter.Services.Api;

/// <summary>Default <see cref="ICollisionAlertsApi"/>.</summary>
public sealed class CollisionAlertsApi : ICollisionAlertsApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;

    public CollisionAlertsApi(HttpClient http, ISignalKBaseUrl baseUrl)
    {
        _http = http;
        _baseUrl = baseUrl;
    }

    public Task<ApiResult> SetPausedAsync(bool paused, CancellationToken ct = default) =>
        // The plugin's handler accepts exactly the numbers 0 and 1, not
        // booleans: {value: true} would be a 400.
        ResourceHttp.PutAsync(_http,
            _baseUrl.Combine(SignalKUrls.CollisionAlertsPausedPath),
            new() { ["value"] = paused ? 1 : 0 }, ct);
}
