using System.Text.Json;
using System.Text.Json.Nodes;
using OnaPlotter.Services.Json;
using OnaPlotter.Utilities;
using ListResult = OnaPlotter.Services.Api.ApiResult<
    System.Collections.Generic.IReadOnlyDictionary<string, OnaPlotter.Services.Api.ServerNotificationEnvelope>>;

namespace OnaPlotter.Services.Api;

/// <summary>
/// Concrete client for SignalK v2 notifications. Fire-and-forget
/// writes; the success state of the request matters less than the
/// delta the server emits in response (every active subscriber sees
/// the new <c>status.acknowledged</c> within a tick, and that's what
/// drives the banner state).
/// <para>
/// Every call has a timeout of 5 s. HttpClient's default 100 s
/// is far too long for an alarm-attention path - a half-baked TLS
/// handshake or RST on a flaky helm Wi-Fi would otherwise stall the
/// single-threaded WASM dispatcher up to 100 s, queueing every
/// subsequent OnAlarmsChanged behind the dead socket. 5 s is the
/// engineering judgement: tight enough that helm gestures still feel
/// fluid, generous enough to absorb a normal LAN round-trip plus a
/// retry on a marginal connection.
/// </para>
/// </summary>
public sealed class NotificationsApi : INotificationsApi
{
    /// <summary>Per-call timeout applied to every SignalK v2
    /// notification REST call. See class summary for sizing rationale.</summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly ILogger<NotificationsApi> _logger;

    public NotificationsApi(HttpClient http, ISignalKBaseUrl baseUrl, ILogger<NotificationsApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _logger = logger;
    }

    /// <inheritdoc/>
    public Task<ApiResult> AcknowledgeAsync(string notificationId, CancellationToken ct = default) =>
        PostActionAsync(SignalKUrls.NotificationAcknowledge(notificationId), ct);

    /// <inheritdoc/>
    public Task<ApiResult> SilenceAsync(string notificationId, CancellationToken ct = default) =>
        PostActionAsync(SignalKUrls.NotificationSilence(notificationId), ct);

    // The server expects a body even for an action without arguments; an
    // empty object is the documented shape.
    private Task<ApiResult> PostActionAsync(string path, CancellationToken ct) =>
        ResourceHttp.PostAsync(_http, _baseUrl.Combine(path), [], ct, CallTimeout);

    /// <inheritdoc/>
    public Task<ApiResult<string>> RaiseAsync(string path, NotificationPayload body, CancellationToken ct = default)
    {
        // SignalK v2 raise: POST /notifications with path, state, method
        // and message as top-level properties; a body that nests them
        // under `value` is rejected with 400 ("Notification `state` or
        // `message` properties are missing!").
        // PostCreateAsync handles the {id} response shape; if a
        // future server change drops the id from the response we get
        // a clean Fail rather than a half-applied state.
        // The server puts the boat's own fix in `position` and ignores one
        // sent there; `data` comes back as it was sent.
        var envelope = new JsonObject
        {
            ["path"] = path,
            ["state"] = body.State,
            ["method"] = new JsonArray([.. body.Method]),
            ["message"] = body.Message,
        };
        var data = new JsonObject();
        if (body.Position is { } position)
            data["position"] = new JsonObject { ["latitude"] = position.Latitude, ["longitude"] = position.Longitude };
        if (body.Tag is { } tag) data["tag"] = tag;
        if (data.Count > 0) envelope["data"] = data;
        return ResourceHttp.PostCreateAsync(_http, _baseUrl.Combine(SignalKUrls.NotificationsPath), envelope, ct, CallTimeout);
    }

    /// <inheritdoc/>
    public Task<ApiResult> ClearAsync(string notificationId, CancellationToken ct = default) =>
        ResourceHttp.DeleteAsync(_http, _baseUrl.Combine(SignalKUrls.NotificationById(notificationId)), ct, CallTimeout);

    /// <inheritdoc/>
    public Task<ApiResult<string>> RaiseMobAsync(string? message, CancellationToken ct = default)
    {
        // Body shape: empty when message is null, otherwise { message }.
        // The server still expects an application/json content-type so
        // we always send an object literal.
        JsonObject body = message is null ? [] : new() { ["message"] = message };
        return ResourceHttp.PostCreateAsync(_http, _baseUrl.Combine(SignalKUrls.NotificationMobRaise), body, ct, CallTimeout);
    }

    /// <inheritdoc/>
    public Task<ApiResult<string>> ReadStateAsync(string path, CancellationToken ct = default) =>
        ResourceHttp.GetJsonAsync(_http, _baseUrl.Combine(SignalKUrls.SelfNotification(path)), _logger,
            static root => root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("value", out var value)
                && value.ValueKind == JsonValueKind.Object
                && value.TryGetProperty("state", out var state)
                && state.ValueKind == JsonValueKind.String
                    ? state.GetString()!
                    : throw new JsonException("no state"),
            ct, CallTimeout);

    /// <inheritdoc/>
    public async Task<ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>> ListActiveAsync(CancellationToken ct = default)
    {
        ApiResult<Dictionary<string, JsonElement>> answer;
        try
        {
            answer = await ResourceHttp.GetJsonAsync(
                _http, _baseUrl.Combine(SignalKUrls.NotificationsPath), _logger,
                SignalkJsonContext.Default.DictionaryStringJsonElement, ct, CallTimeout);
        }
        // A caller that gave up has no list either.
        catch (OperationCanceledException) { return ListResult.Fail("given up"); }
        if (!answer.Success) return ListResult.Fail(answer.Error, answer.StatusCode);
        if (answer.Value is not { } entries) return ListResult.Unreadable("no list");

        // One by one: any plugin may have an entry in it that cannot be read.
        var active = new Dictionary<string, ServerNotificationEnvelope>(entries.Count);
        foreach (var (id, json) in entries)
        {
            try
            {
                if (json.Deserialize(SignalkJsonContext.Default.ServerNotificationEnvelope) is { } entry)
                    active[id] = entry with { RawValue = json.Field("value") };
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                _logger.LogWarning("Notification {Id} cannot be read: {Message}", id, ex.Message);
            }
        }
        return ListResult.Ok(active);
    }
}
