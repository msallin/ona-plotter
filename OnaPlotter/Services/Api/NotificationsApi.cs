using System.Text.Json;

namespace OnaPlotter.Services.Api;

/// <summary>
/// Concrete client for SignalK v2 notifications. Fire-and-forget
/// writes; the success state of the request matters less than the
/// delta the server emits in response (every active subscriber sees
/// the new <c>status.acknowledged</c> within a tick, and that's what
/// drives the banner state).
/// <para>
/// Every call applies a per-call 5 s timeout via a linked
/// <see cref="CancellationTokenSource"/>. HttpClient's default 100 s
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
    public async Task<ApiResult> AcknowledgeAsync(string notificationId, CancellationToken ct = default)
    {
        // Server expects a body even for a no-arg action; an empty
        // object is the documented shape and is what every other v2
        // POST endpoint accepts. ResourceHttp.PostAsync sends it as
        // application/json so the server's content-type check passes.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallTimeout);
        try
        {
            return await ResourceHttp.PostAsync(_http,
                _baseUrl.Combine(SignalKUrls.NotificationAcknowledge(notificationId)),
                new { }, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return TimedOutResult();
        }
    }

    /// <inheritdoc/>
    public async Task<ApiResult> SilenceAsync(string notificationId, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallTimeout);
        try
        {
            return await ResourceHttp.PostAsync(_http,
                _baseUrl.Combine(SignalKUrls.NotificationSilence(notificationId)),
                new { }, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return TimedOutResult();
        }
    }

    /// <inheritdoc/>
    public async Task<ApiResult<string>> RaiseAsync(string path, NotificationPayload body, CancellationToken ct = default)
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
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallTimeout);
        object envelope = body.Position is { } position
            ? new { path, state = body.State, method = body.Method, message = body.Message, data = new { position } }
            : new { path, state = body.State, method = body.Method, message = body.Message };
        try
        {
            return await ResourceHttp.PostCreateAsync(_http,
                _baseUrl.Combine(SignalKUrls.NotificationsPath),
                envelope, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return TimedOutValueResult<string>();
        }
    }

    /// <inheritdoc/>
    public async Task<ApiResult> ClearAsync(string notificationId, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallTimeout);
        try
        {
            return await ResourceHttp.DeleteAsync(_http,
                _baseUrl.Combine(SignalKUrls.NotificationById(notificationId)),
                cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return TimedOutResult();
        }
    }

    /// <inheritdoc/>
    public async Task<ApiResult<string>> RaiseMobAsync(string? message, CancellationToken ct = default)
    {
        // Body shape: empty when message is null, otherwise { message }.
        // The server still expects an application/json content-type so
        // we always send an object literal.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallTimeout);
        object body = message is null ? new { } : new { message };
        try
        {
            return await ResourceHttp.PostCreateAsync(_http,
                _baseUrl.Combine(SignalKUrls.NotificationMobRaise),
                body, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return TimedOutValueResult<string>();
        }
    }

    /// <inheritdoc/>
    public async Task<ApiResult<string>> ReadStateAsync(string path, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallTimeout);
        try
        {
            return await ResourceHttp.GetJsonAsync(_http,
                _baseUrl.Combine(SignalKUrls.SelfNotification(path)), _logger,
                static root => root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("value", out var value)
                    && value.ValueKind == JsonValueKind.Object
                    && value.TryGetProperty("state", out var state)
                    && state.ValueKind == JsonValueKind.String
                        ? state.GetString()!
                        : throw new JsonException("no state"),
                cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return TimedOutValueResult<string>();
        }
    }

    // The per-call linked CTS makes ResourceHttp's own
    // `when (!ct.IsCancellationRequested)` filter blind to the timeout
    // case: the linked token IS cancelled when CallTimeout fires, so
    // ResourceHttp's catch is skipped and the OperationCanceledException
    // propagates instead of returning ApiResult.Fail. The wrapper here
    // catches it again with the OUTER ct as the discriminator: if the
    // caller didn't ask to cancel, this is the per-call timeout and we
    // surface it as a structured Fail (so MOB retry loops, alarm
    // publish flows, and Dismiss-All paths see a clean result instead
    // of a faulted Task).
    private static ApiResult TimedOutResult() =>
        ApiResult.Fail($"request timed out after {(int)CallTimeout.TotalSeconds}s");

    private static ApiResult<T> TimedOutValueResult<T>() =>
        ApiResult<T>.Fail($"request timed out after {(int)CallTimeout.TotalSeconds}s");

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, ServerNotificationEnvelope>?> ListActiveAsync(CancellationToken ct = default)
    {
        // Uses the same per-call timeout as the action verbs; a slow
        // GET on the boot path shouldn't stall the alarm pipeline.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallTimeout);
        try
        {
            return await ResourceHttp.GetDictAsync<ServerNotificationEnvelope>(
                _http, _baseUrl.Combine(SignalKUrls.NotificationsPath),
                _logger, cts.Token).ConfigureAwait(false);
        }
        // The per-call timeout is a "caller" cancel from ResourceHttp's
        // point of view, so it propagates out of GetDictAsync; this
        // boot-path read reports it (and a real caller cancel) as
        // "no list".
        catch (OperationCanceledException) { return null; }
    }
}
