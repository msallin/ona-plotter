using System.Text.Json.Nodes;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>Commands to the pilot over the server's v2 Autopilot API
/// (<c>/signalk/v2/api/vessels/self/autopilots/...</c>). A command that did not
/// get through, or found no pilot, is a failed <see cref="ApiResult"/> for the
/// helm to be told of.</summary>
public sealed class AutopilotApi : IAutopilotApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;

    public AutopilotApi(HttpClient http, ISignalKBaseUrl baseUrl)
    {
        _http = http;
        _baseUrl = baseUrl;
    }

    public Task<ApiResult> SetStateAsync(string state, CancellationToken ct = default) =>
        ResourceHttp.PutAsync(_http, _baseUrl.Combine(SignalKUrls.AutopilotStatePath),
            new() { ["value"] = state }, ct);

    public Task<ApiResult> AdjustHeadingAsync(double deltaDeg, CancellationToken ct = default)
    {
        var body = new JsonObject { ["value"] = deltaDeg * GeoMath.DegToRad, ["units"] = "rad" };
        return ResourceHttp.PutAsync(_http, _baseUrl.Combine(SignalKUrls.AutopilotAdjustHeadingPath), body, ct);
    }
}
