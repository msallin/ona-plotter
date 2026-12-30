using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Components.WebAssembly.Http;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Services.Api;

/// <summary>
/// Shared plumbing for SignalK <c>/resources/*</c> HTTP clients.
/// Routes, waypoints, notes, and regions all follow the same
/// dict-keyed-by-id shape on GET and the same URL-encoded DELETE; this
/// helper factors those two primitives so each resource API stays a
/// thin layer over its domain-specific concerns (payload shape,
/// geometry parsing) instead of re-implementing transport semantics.
///
/// Every request goes through one failure policy: a non-success
/// status, transport failure or HttpClient timeout becomes a failed
/// <see cref="ApiResult"/> / <see cref="ApiResult{T}"/> (or the null
/// sentinel of <see cref="GetDictAsync{T}"/>), never an exception into
/// Blazor's renderer. Only a caller-initiated cancellation propagates,
/// and <see cref="GetResourcesAsync{T}"/> throws for a list it could not
/// get.
/// </summary>
internal static class ResourceHttp
{
    /// <summary>
    /// GETs a SignalK resource collection (<c>{ id: resource }</c>) and
    /// reads each entry with <paramref name="read"/> (one of
    /// <see cref="ResourceNormalizer"/>'s, which keep its JSON) and
    /// <paramref name="normalize"/>. An entry
    /// that cannot be read or used is left out, named in
    /// <see cref="ResourceList{T}.Unusable"/>, and the rest load:
    /// one client's malformed resource must not hide the others. Throws
    /// <see cref="HttpRequestException"/> when the request itself fails: an
    /// empty list would say the server has none, and take every hazard area
    /// and MOB mark off the chart.
    /// </summary>
    public static async Task<ResourceList<T>> GetResourcesAsync<T>(
        HttpClient http, string url, ILogger logger, Func<JsonElement, T?> read, Func<string, T, T?> normalize,
        CancellationToken ct = default) where T : class, Models.IStoredResource
    {
        var dict = await GetDictAsync(http, url, logger, SignalkJsonContext.Default.DictionaryStringJsonElement, ct)
            ?? throw new HttpRequestException($"{url} could not be read");
        var resources = new ResourceList<T>(dict.Count);
        foreach (var (id, value) in dict)
        {
            try
            {
                if (read(value) is { } resource && normalize(id, resource) is { } normalized)
                    resources.Add(normalized);
                else
                    resources.Unusable.Add(id);
            }
            catch (Exception ex) when (IsMalformed(ex))
            {
                resources.Unusable.Add(id);
                logger.LogWarning(ex, "[resources] dropping '{Id}' from {Url}: {Reason}", id, url, ex.Message);
            }
        }
        if (resources.Unusable.Count > 0)
            logger.LogInformation("[resources] of no use from {Url}: {Ids}", url, string.Join(", ", resources.Unusable));
        return resources;
    }

    /// <summary>
    /// GETs a SignalK resource collection and deserialises the
    /// returned map to <c>Dictionary&lt;string, T&gt;</c>. Null on any
    /// failure (non-2xx, transport error, timeout, malformed body) so
    /// callers can early-return with an empty list. Failure policy is
    /// <see cref="GetJsonAsync{T}(HttpClient, string, ILogger, JsonTypeInfo{T}, CancellationToken, TimeSpan?, bool, TimeProvider?, Action{HttpRequestMessage}?)"/>'s.
    /// </summary>
    public static async Task<Dictionary<string, T>?> GetDictAsync<T>(
        HttpClient http, string url, ILogger logger, JsonTypeInfo<Dictionary<string, T>> type,
        CancellationToken ct = default, TimeSpan? timeout = null)
    {
        var result = await GetJsonAsync(http, url, logger, type, ct, timeout);
        return result.Success ? result.Value : null;
    }

    /// <summary>
    /// GETs <paramref name="url"/> and deserialises the body to
    /// <typeparamref name="T"/>. The shared read policy for every
    /// SignalK client and the geocoders:
    /// <list type="bullet">
    ///   <item>2xx: <c>Ok(value)</c> (value may be null for a JSON
    ///   <c>null</c> body).</item>
    ///   <item>non-2xx: <c>Fail</c> carrying the server's error text
    ///   and <see cref="ApiResult{T}.StatusCode"/>; not logged, since
    ///   404 is how optional plugins say "not installed".</item>
    ///   <item>transport failure, timeout (<paramref name="timeout"/>, else
    ///   HttpClient's own), malformed JSON:
    ///   <c>Fail</c> without status code, logged as a warning.</item>
    ///   <item>caller-initiated cancellation: rethrown, so a deliberate
    ///   cancel surfaces as a cancel.</item>
    /// </list>
    /// <paramref name="type"/> says how the body is read; it comes from a
    /// source-generated context (<see cref="SignalkJsonContext"/>). With
    /// <paramref name="revalidate"/> the browser asks the server before it
    /// answers from its HTTP cache. <paramref name="time"/> measures
    /// <paramref name="timeout"/>; null for the system clock.
    /// <paramref name="prepare"/> adds to the request what a server asks of it.
    /// </summary>
    public static Task<ApiResult<T>> GetJsonAsync<T>(
        HttpClient http, string url, ILogger logger, JsonTypeInfo<T> type, CancellationToken ct = default,
        TimeSpan? timeout = null, bool revalidate = false, TimeProvider? time = null,
        Action<HttpRequestMessage>? prepare = null)
    {
        return GetCoreAsync(http, url, logger,
            static (content, typeInfo, token) => content.ReadFromJsonAsync(typeInfo, token),
            type, ct, timeout, revalidate, time, prepare);
    }

    /// <summary>
    /// Same policy as <see cref="GetJsonAsync{T}(HttpClient, string, ILogger, JsonTypeInfo{T}, CancellationToken, TimeSpan?, bool, TimeProvider?, Action{HttpRequestMessage}?)"/>
    /// for bodies whose shape needs hand parsing (multi-shape payloads,
    /// positional history rows). <paramref name="parse"/> runs against
    /// the root element of a document that is disposed afterwards, so
    /// it must not let the element escape. What it throws for data it
    /// cannot read (<see cref="IsMalformed"/>) is a malformed body.
    /// </summary>
    public static Task<ApiResult<T>> GetJsonAsync<T>(
        HttpClient http, string url, ILogger logger, Func<JsonElement, T> parse,
        CancellationToken ct = default, TimeSpan? timeout = null, TimeProvider? time = null)
    {
        return GetCoreAsync(http, url, logger,
            static async (content, parser, token) =>
            {
                await using var stream = await content.ReadAsStreamAsync(token);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: token);
                return parser(doc.RootElement);
            },
            parse, ct, timeout, time: time);
    }

    /// <summary>
    /// Same policy as <see cref="GetJsonAsync{T}(HttpClient, string, ILogger, JsonTypeInfo{T}, CancellationToken, TimeSpan?, bool, TimeProvider?, Action{HttpRequestMessage}?)"/>
    /// for endpoints whose body is not reliably JSON (e.g.
    /// <c>/signalk/v1/api/self</c>, which some servers answer with a
    /// bare, unquoted URN). Returns the raw body text.
    /// </summary>
    public static Task<ApiResult<string>> GetTextAsync(
        HttpClient http, string url, ILogger logger, CancellationToken ct = default)
    {
        return GetCoreAsync<string, object?>(http, url, logger,
            static async (content, _, token) => await content.ReadAsStringAsync(token),
            null, ct);
    }

    private static async Task<ApiResult<T>> GetCoreAsync<T, TState>(
        HttpClient http, string url, ILogger logger,
        Func<HttpContent, TState, CancellationToken, Task<T?>> read, TState state,
        CancellationToken ct, TimeSpan? timeout = null, bool revalidate = false, TimeProvider? time = null,
        Action<HttpRequestMessage>? prepare = null)
    {
        using var deadline = Deadline(timeout, time);
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline?.Token ?? default);
        var token = limited.Token;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (revalidate) request.SetBrowserRequestCache(BrowserRequestCache.NoCache);
            prepare?.Invoke(request);
            using var response = await http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                return ApiResult<T>.Fail(
                    await ReadErrorAsync(response, token) ?? $"HTTP {status}", status);
            }
            // Only the body: what the request itself throws is no malformed answer.
            try
            {
                return new ApiResult<T>(true, await read(response.Content, state, token));
            }
            catch (Exception ex) when (IsMalformed(ex))
            {
                logger.LogWarning("GET {Url} returned a malformed body: {Message}", url, ex.Message);
                return ApiResult<T>.Fail("malformed response");
            }
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("GET {Url} failed: {Message}", url, ex.Message);
            return ApiResult<T>.Fail(ex.Message);
        }
        // A timeout (no caller cancel) is a failure the UI can render; a
        // caller cancel propagates.
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("GET {Url} timed out", url);
            return ApiResult<T>.Fail(TimedOut(timeout));
        }
    }

    // HttpClient's own timeout is far too long for some calls.
    private static CancellationTokenSource? Deadline(TimeSpan? timeout, TimeProvider? time) =>
        timeout is { } limit ? new CancellationTokenSource(limit, time ?? TimeProvider.System) : null;

    private static string TimedOut(TimeSpan? timeout) =>
        timeout is { } limit ? $"request timed out after {(int)limit.TotalSeconds}s" : "request timed out";

    /// <summary>
    /// The write-side failure policy shared by DELETE / POST / PUT: a
    /// 2xx goes to <paramref name="onSuccess"/>; a non-2xx becomes a
    /// failure carrying the server's error text and status code (so
    /// retry loops can treat 404 as "already gone"); a transport failure
    /// or timeout (<paramref name="timeout"/>, else HttpClient's own)
    /// becomes a failure without a status.
    /// Caller-initiated cancellation rethrows so a deliberate cancel
    /// surfaces as a cancel; HttpClient's internal timeout (ct is never
    /// user-driven for fire-and-forget callers like AutoAdvanceAsync)
    /// lands as a failure rather than bubbling up to Blazor's renderer
    /// error UI.
    /// </summary>
    private static async Task<TResult> SendCoreAsync<TResult>(
        Func<CancellationToken, Task<HttpResponseMessage>> send,
        Func<HttpResponseMessage, CancellationToken, Task<TResult>> onSuccess,
        Func<string?, int?, TResult> fail,
        CancellationToken ct, TimeSpan? timeout)
    {
        using var deadline = Deadline(timeout, null);
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline?.Token ?? default);
        var token = limited.Token;
        try
        {
            using var response = await send(token);
            if (response.IsSuccessStatusCode) return await onSuccess(response, token);
            return fail(
                await ReadErrorAsync(response, token) ?? $"HTTP {(int)response.StatusCode}",
                (int)response.StatusCode);
        }
        catch (HttpRequestException ex) { return fail(ex.Message, null); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return fail(TimedOut(timeout), null); }
        catch (Exception ex) when (IsMalformed(ex)) { return fail(Unwritable(ex), null); }
    }

    // What System.Text.Json throws for data it cannot read or write. Text that
    // is no valid Unicode, which a server may send and a stored resource may
    // have, is not told by a JsonException.
    internal static bool IsMalformed(Exception ex) =>
        ex is JsonException or InvalidOperationException or ArgumentException;

    private static string Unwritable(Exception ex) => $"the request could not be made: {ex.Message}";

    /// <summary><paramref name="body"/> as it goes to the server; a failure
    /// when it cannot be written.</summary>
    public static ApiResult<JsonElement> Body(JsonObject body)
    {
        try { return ApiResult<JsonElement>.Ok(JsonSerializer.SerializeToElement(body, SignalkJsonContext.Default.JsonObject)); }
        catch (Exception ex) when (IsMalformed(ex)) { return ApiResult<JsonElement>.Fail(Unwritable(ex)); }
    }

    private static Task<ApiResult> SendAsync(
        Func<CancellationToken, Task<HttpResponseMessage>> send, CancellationToken ct, TimeSpan? timeout = null)
        => SendCoreAsync(send, static (_, _) => Task.FromResult(ApiResult.Ok), ApiResult.Fail, ct, timeout);

    /// <summary>
    /// DELETEs a specific resource by URL. Returns an
    /// <see cref="ApiResult"/> so callers can surface the server's
    /// error body on failure; happy path is the singleton
    /// <see cref="ApiResult.Ok"/>.
    /// </summary>
    public static Task<ApiResult> DeleteAsync(
        HttpClient http, string url, CancellationToken ct = default, TimeSpan? timeout = null)
        => SendAsync(token => http.DeleteAsync(url, token), ct, timeout);

    /// <summary>
    /// POSTs a JSON body. <see cref="PostCreateAsync"/> is the variant
    /// that returns the id the server gave what it created.
    /// </summary>
    public static Task<ApiResult> PostAsync(
        HttpClient http, string url, JsonObject body, CancellationToken ct = default, TimeSpan? timeout = null)
        => SendAsync(token => http.PostAsJsonAsync(url, body, SignalkJsonContext.Default.JsonObject, token), ct, timeout);

    /// <summary>PUTs a JSON body.</summary>
    public static Task<ApiResult> PutAsync(
        HttpClient http, string url, JsonObject body, CancellationToken ct = default)
        => PutAsync(http, url, body, SignalkJsonContext.Default.JsonObject, ct);

    /// <summary>PUTs a body of a type of its own, written as
    /// <paramref name="type"/> says.</summary>
    public static Task<ApiResult> PutAsync<T>(
        HttpClient http, string url, T body, JsonTypeInfo<T> type, CancellationToken ct = default)
        => SendAsync(token => http.PutAsJsonAsync(url, body, type, token), ct);

    /// <summary>GETs one resource. <paramref name="read"/> makes it of the
    /// answer; null, or what <see cref="IsMalformed"/> knows, when it cannot be one.
    /// Failure policy is
    /// <see cref="GetJsonAsync{T}(HttpClient, string, ILogger, JsonTypeInfo{T}, CancellationToken, TimeSpan?, bool, TimeProvider?, Action{HttpRequestMessage}?)"/>'s.</summary>
    public static async Task<ApiResult<T>> GetResourceAsync<T>(
        HttpClient http, string url, ILogger logger, Func<JsonElement, T?> read, CancellationToken ct) where T : class
    {
        var r = await GetJsonAsync(http, url, logger, SignalkJsonContext.Default.JsonElement, ct);
        if (!r.Success) return ApiResult<T>.Fail(r.Error, r.StatusCode);
        T? resource = null;
        try { resource = read(r.Value); }
        catch (Exception ex) when (IsMalformed(ex)) { logger.LogWarning(ex, "[resources] malformed {Url}", url); }
        return resource is null ? ApiResult<T>.Fail("malformed response", (int)System.Net.HttpStatusCode.OK) : ApiResult<T>.Ok(resource);
    }

    /// <summary>PUTs a whole resource, which creates it at the id of
    /// <paramref name="url"/> or replaces the one there. The resource that comes
    /// back is as the server holds it once it has taken the body, read the way a
    /// delta of it is.</summary>
    /// <param name="http">The client.</param>
    /// <param name="url">The resource's address.</param>
    /// <param name="body">The resource.</param>
    /// <param name="read">Reads it back; null when nothing could be shown of
    /// it, and then it is not sent.</param>
    /// <param name="ct">Gives the request up. It may have got through, so the
    /// outcome is an unknown one then.</param>
    public static async Task<ResourceWriteResult<T>> PutResourceAsync<T>(
        HttpClient http, string url, JsonObject body, Func<JsonElement, T?> read, CancellationToken ct) where T : class
    {
        var made = Body(body);
        if (!made.Success) return ResourceWriteResult<T>.Refused(made.Error!);
        if (read(made.Value) is not { } written)
            return ResourceWriteResult<T>.Refused("it would have no usable position");
        try
        {
            var r = await PutAsync(http, url, made.Value, SignalkJsonContext.Default.JsonElement, ct);
            return r.Success
                ? ResourceWriteResult<T>.Stored(written)
                : ResourceWriteResult<T>.Failed(written, r.Error, r.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ResourceWriteResult<T>.Failed(written, "given up", null);
        }
    }

    /// <summary>
    /// POSTs a resource-create body and returns the new resource id
    /// in <c>Value</c>. A 2xx answer without an id is a failure: the caller
    /// has nothing to reach the resource by.
    /// </summary>
    public static Task<ApiResult<string>> PostCreateAsync(
        HttpClient http, string url, JsonObject body, CancellationToken ct = default, TimeSpan? timeout = null)
        => SendCoreAsync(
            token => http.PostAsJsonAsync(url, body, SignalkJsonContext.Default.JsonObject, token),
            async (response, token) =>
            {
                var id = ParseCreatedId(await response.Content.ReadAsStringAsync(token));
                return string.IsNullOrEmpty(id)
                    ? ApiResult<string>.Fail("server accepted the create but returned no id")
                    : ApiResult<string>.Ok(id);
            },
            ApiResult<string>.Fail, ct, timeout);

    /// <summary>
    /// Extracts the server's error string from a non-2xx body. Two
    /// JSON shapes tolerated:
    /// <list type="bullet">
    ///   <item><c>{"error": "..."}</c> - SK v2 radar-control rejections
    ///   and older custom endpoints.</item>
    ///   <item><c>{"state": "FAILED", "statusCode": ..., "message": "..."}</c>
    ///   - the SK v2 standard error envelope used by the notifications,
    ///   resources, and course routers. Without this branch the helm
    ///   sees a bare "HTTP 400" in the log when the server already
    ///   spelled the failure out (e.g. "Alarm already acknowledged!").</item>
    /// </list>
    /// Bare text bodies are accepted as-is. Null when nothing readable.
    /// </summary>
    private static async Task<string?> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        // HttpClient has the body by now: a cancel, a timeout or a lost
        // connection while it came in has ended the request before this.
        string body;
        try { body = await response.Content.ReadAsStringAsync(ct); }
        // A charset nobody knows: the status still tells.
        catch (InvalidOperationException) { return null; }
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("error", out var e) &&
                    e.ValueKind == JsonValueKind.String)
                {
                    return e.GetString();
                }
                // SK v2 standard error envelope: try `message`
                // when `error` isn't present.
                if (doc.RootElement.TryGetProperty("message", out var m) &&
                    m.ValueKind == JsonValueKind.String)
                {
                    return m.GetString();
                }
            }
        }
        catch (Exception ex) when (IsMalformed(ex))
        {
            // Non-JSON body - trim and cap to keep a wild 4k
            // HTML error page from blowing a toast popover.
            return body.Length > 200 ? body[..200] : body;
        }
        return null;
    }

    // Servers answer a create with the id as a JSON string, as the "id" of a
    // status object, or as bare text. JSON of any other kind names nothing: its
    // text taken for an id would name a resource that no request can reach.
    private static string? ParseCreatedId(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return root.ValueKind switch
            {
                JsonValueKind.String => root.GetString(),
                JsonValueKind.Object when root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                    => id.GetString(),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return body.Trim();
        }
        // An id that is no valid Unicode.
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
