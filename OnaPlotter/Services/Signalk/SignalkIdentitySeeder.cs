using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// One-shot REST reads of who the self vessel is. The name and call sign are
/// set once in the server's settings, and not every server replays them to a
/// new subscription. Each is read by itself: the whole vessel tree is large.
/// <code>
///   GET /signalk/v1/api/vessels/self/name                       "Ona"
///   GET /signalk/v1/api/vessels/self/mmsi                       "269123456"
///   GET /signalk/v1/api/vessels/self/communication/callsignVhf  { "value": "HE1234" }
/// </code>
/// </summary>
public sealed class SignalkIdentitySeeder
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly ILogger<SignalkIdentitySeeder> _logger;
    private readonly Action<VesselIdentity> _seed;

    public SignalkIdentitySeeder(HttpClient http, ISignalKBaseUrl baseUrl,
        ILogger<SignalkIdentitySeeder> logger, Action<VesselIdentity> seed)
    {
        _http = http;
        _baseUrl = baseUrl;
        _logger = logger;
        _seed = seed;
    }

    /// <summary>Best-effort: what cannot be read is left out of the
    /// shares.</summary>
    public async Task SeedAsync(CancellationToken ct)
    {
        try
        {
            var name = ReadAsync("name", ct);
            var mmsi = ReadAsync("mmsi", ct);
            var callSign = ReadAsync("communication.callsignVhf", ct);
            _seed(new VesselIdentity(await name, await mmsi, await callSign));
        }
        catch (OperationCanceledException) { }
    }

    private async Task<string?> ReadAsync(string path, CancellationToken ct)
    {
        var url = _baseUrl.Combine(SignalKUrls.SelfValue(path));
        var result = await ResourceHttp.GetJsonAsync(_http, url, _logger, static root => Text(root), ct);
        // Not set on this server, as often: nothing to warn of.
        if (!result.Success) _logger.LogDebug("self vessel {Url} failed: {Status} {Error}", url, result.StatusCode, result.Error);
        return result.Value;
    }

    /// <summary>The identity in the root delta value; a part that is missing,
    /// blank or no text is null.</summary>
    internal static VesselIdentity Read(JsonElement vessel) => new(
        Text(ResourceNormalizer.Field(vessel, "name")), Text(ResourceNormalizer.Field(vessel, "mmsi")),
        Text(ResourceNormalizer.Field(ResourceNormalizer.Field(vessel, "communication"), "callsignVhf")));

    // Plain, or as { "value": ... }.
    private static string? Text(JsonElement value) =>
        SignalkDraftSeeder.UnwrapValue(value).TextOrNull() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
}
