using System.Text.Json;
using Microsoft.Extensions.Logging;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// One-shot REST fetch of the Signal K Collision Alerts plugin's own-vessel
/// state. The plugin publishes <c>navigation.collisionAlerts.paused</c>
/// once on start and then only on change, so a plotter that connects
/// later would not learn the plugin is installed (or paused) until
/// somebody toggles it.
/// <para>The status heartbeat is deliberately not seeded: a value read
/// from the server's tree says nothing about whether the plugin is still
/// running, and the live heartbeat arrives on its own within its
/// period.</para>
/// <para>Started on every connect by <see cref="SignalkConnectSeeding"/>.</para>
/// </summary>
public sealed class SignalkCollisionAlertsSeeder
{
    /// <summary>v1 REST node holding the plugin's self paths.</summary>
    internal const string Path = "/signalk/v1/api/vessels/self/navigation/collisionAlerts";

    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly NavigationData _data;
    private readonly ILogger<SignalkCollisionAlertsSeeder> _logger;
    private readonly Action _onDataChanged;

    public SignalkCollisionAlertsSeeder(
        HttpClient http,
        ISignalKBaseUrl baseUrl,
        NavigationData data,
        ILogger<SignalkCollisionAlertsSeeder> logger,
        Action onDataChanged)
    {
        _http = http;
        _baseUrl = baseUrl;
        _data = data;
        _logger = logger;
        _onDataChanged = onDataChanged;
    }

    /// <summary>
    /// Fetches the node and applies <c>paused</c> on every connect, so a
    /// flag that changed while this plotter was away is corrected.
    /// Best-effort: 404 (plugin not installed) stays at Debug; transport
    /// and malformed-body failures follow <see cref="ResourceHttp"/>'s
    /// Warning policy. A live delta that arrived while the request was in
    /// flight wins, so a slow response cannot roll the flag back.
    /// </summary>
    /// <remarks>
    /// Response shape on signalk-server:
    /// <code>{ "paused": { "value": 0, "$source": "collision-alerts",
    ///                     "timestamp": "...", "meta": {...} },
    ///   "status": { "value": {...}, ... } }</code>
    /// </remarks>
    public async Task SeedAsync(CancellationToken ct)
    {
        try
        {
            var url = _baseUrl.Combine(Path);
            int revision = _data.CollisionAlertsPausedRevision;
            var result = await ResourceHttp.GetJsonAsync(_http, url, _logger, static root => ReadPaused(root), ct);
            if (!result.Success)
            {
                _logger.LogDebug("Collision Alerts endpoint {Url} failed: {Status} {Error}",
                    url, result.StatusCode, result.Error);
                return;
            }
            if (result.Value is not { } paused) return;
            if (_data.SeedCollisionAlertsPaused(paused, revision))
                _onDataChanged.Invoke();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Extracts <c>paused.value</c> as a number, or null when the
    /// node has none.
    /// <code>
    /// {"paused":{"value":1}}  -> 1
    /// {"paused":1}            -> 1   (bare leaf)
    /// {"status":{...}}        -> null
    /// </code></summary>
    internal static double? ReadPaused(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("paused", out var pausedEl))
            return null;
        var value = SignalkDraftSeeder.UnwrapValue(pausedEl);
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d) && double.IsFinite(d)
            ? d
            : null;
    }
}
