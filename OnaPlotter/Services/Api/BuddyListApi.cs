using System.Text.Json;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>HTTP client for sbender9/signalk-buddylist-plugin's REST
/// surface (<see cref="SignalKUrls.BuddiesPath"/>). Returns the helm's
/// buddy list as <see cref="SignalkBuddy"/> records keyed by URN; the caller
/// adds "vessels." for <see cref="OnaPlotter.Services.AisStore.UpdateBuddies"/>,
/// which stamps the IsBuddy flag on every tracked vessel. Null when the plugin
/// isn't installed or the request fails, which says nothing about who is a
/// buddy. Transport and error policy is <see cref="ResourceHttp"/>'s.</summary>
public sealed class BuddyListApi : IBuddyListApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly ILogger<BuddyListApi> _logger;

    public BuddyListApi(HttpClient http, ISignalKBaseUrl baseUrl, ILogger<BuddyListApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SignalkBuddy>?> GetAllAsync(CancellationToken ct = default)
    {
        // The plugin returns an object keyed by URN:
        //   { "urn:mrn:imo:mmsi:1234": { "name": "Friend boat" }, ... }
        var result = await ResourceHttp.GetJsonAsync(
            _http, _baseUrl.Combine(SignalKUrls.BuddiesPath), _logger,
            Json.SignalkJsonContext.Default.DictionaryStringJsonElement, ct);
        if (!result.Success) return null;
        if (result.Value is null) return Array.Empty<SignalkBuddy>();

        var list = new List<SignalkBuddy>(result.Value.Count);
        foreach (var (urn, body) in result.Value)
        {
            string? name = null;
            if (body.ValueKind == JsonValueKind.Object
                && body.TryGetProperty("name", out var n)
                && n.ValueKind == JsonValueKind.String)
            {
                name = n.GetString();
            }
            list.Add(new SignalkBuddy(urn, name ?? urn));
        }
        return list;
    }

    public async Task<ApiResult> AddAsync(string urn, string name, CancellationToken ct = default)
    {
        var result = await ResourceHttp.PostAsync(
            _http, _baseUrl.Combine(SignalKUrls.BuddiesPath), new() { ["urn"] = urn, ["name"] = name }, ct);
        return Logged(result, "add");
    }

    public async Task<ApiResult> RemoveAsync(string urn, CancellationToken ct = default)
    {
        var result = await ResourceHttp.DeleteAsync(_http, _baseUrl.Combine(SignalKUrls.Buddy(urn)), ct);
        return Logged(result, "delete");
    }

    private ApiResult Logged(ApiResult result, string verb)
    {
        if (result.Success) return result;
        _logger.LogWarning("Buddy {Verb} failed: {Error} (HTTP {Status})", verb, result.Error, result.StatusCode);
        return result;
    }
}
