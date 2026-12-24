using System.Text.Json;
using Microsoft.AspNetCore.Components.WebAssembly.Http;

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
    /// <summary>SignalK uses camelCase JSON property names; our DTO
    /// records are Pascal-case (no [JsonPropertyName] attributes
    /// for terseness). Default System.Text.Json options are
    /// case-sensitive, so the deserialiser would silently
    /// drop every camelCased value and the caller would see
    /// `default` for every property (MOB recovery on reload, for
    /// example, would get a null State on every entry and skip
    /// them all). Setting PropertyNameCaseInsensitive once here
    /// covers every GetDict caller without per-DTO attribute
    /// churn; existing [JsonPropertyName] attributes still take
    /// priority where they exist. The WebSocket resource deltas read
    /// with the same options, so a resource parses alike on both
    /// paths.</summary>
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// GETs a SignalK resource collection (<c>{ id: resource }</c>) and
    /// reads each entry with <see cref="ResourceNormalizer.Read{T}"/>
    /// (which keeps its JSON), or <paramref name="read"/> in its place, and
    /// <paramref name="normalize"/>. An entry
    /// that cannot be read or used is left out, named in
    /// <see cref="ResourceList{T}.Unusable"/>, and the rest load:
    /// one client's malformed resource must not hide the others. Throws
    /// <see cref="HttpRequestException"/> when the request itself fails: an
    /// empty list would say the server has none, and take every hazard area
    /// and MOB mark off the chart.
    /// </summary>
    public static async Task<List<T>> GetResourcesAsync<T>(
        HttpClient http, string url, ILogger logger, Func<string, T, T?> normalize,
        CancellationToken ct = default, Func<JsonElement, T?>? read = null) where T : class, Models.IStoredResource
    {
        read ??= ResourceNormalizer.Read<T>;
        var dict = await GetDictAsync<JsonElement>(http, url, logger, ct)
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
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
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
    /// <see cref="GetJsonAsync{T}(HttpClient, string, ILogger, CancellationToken, JsonSerializerOptions?, TimeSpan?, bool)"/>'s.
    /// </summary>
    public static async Task<Dictionary<string, T>?> GetDictAsync<T>(
        HttpClient http, string url, ILogger logger, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        var result = await GetJsonAsync<Dictionary<string, T>>(http, url, logger, ct, timeout: timeout);
        return result.Success ? result.Value : null;
    }

    /// <summary>
    /// GETs <paramref name="url"/> and deserialises the body to
    /// <typeparamref name="T"/>. The shared read policy for every
    /// SignalK client:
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
    /// Defaults to case-insensitive property matching; pass
    /// <paramref name="options"/> to override (e.g.
    /// <see cref="JsonSerializerOptions.Web"/> for DTOs that rely on the
    /// <c>System.Net.Http.Json</c> defaults). With <paramref name="revalidate"/>
    /// the browser asks the server before it answers from its HTTP cache.
    /// </summary>
    public static Task<ApiResult<T>> GetJsonAsync<T>(
        HttpClient http, string url, ILogger logger, CancellationToken ct = default,
        JsonSerializerOptions? options = null, TimeSpan? timeout = null, bool revalidate = false)
    {
        return GetCoreAsync(http, url, logger,
            static async (content, opts, token) =>
                await content.ReadFromJsonAsync<T>(opts, token),
            options ?? JsonOptions, ct, timeout, revalidate);
    }

    /// <summary>
    /// Same policy as <see cref="GetJsonAsync{T}(HttpClient, string, ILogger, CancellationToken, JsonSerializerOptions?, TimeSpan?, bool)"/>
    /// for bodies whose shape needs hand parsing (multi-shape payloads,
    /// positional history rows). <paramref name="parse"/> runs against
    /// the root element of a document that is disposed afterwards, so
    /// it must not let the element escape. A <see cref="JsonException"/>
    /// thrown by <paramref name="parse"/> is treated as a malformed body.
    /// </summary>
    public static Task<ApiResult<T>> GetJsonAsync<T>(
        HttpClient http, string url, ILogger logger, Func<JsonElement, T> parse,
        CancellationToken ct = default, TimeSpan? timeout = null)
    {
        return GetCoreAsync(http, url, logger,
            static async (content, parser, token) =>
            {
                await using var stream = await content.ReadAsStreamAsync(token);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: token);
                return parser(doc.RootElement);
            },
            parse, ct, timeout);
    }

    /// <summary>
    /// Same policy as <see cref="GetJsonAsync{T}(HttpClient, string, ILogger, CancellationToken, JsonSerializerOptions?, TimeSpan?, bool)"/>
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
        CancellationToken ct, TimeSpan? timeout = null, bool revalidate = false)
    {
        using var limited = Limited(ct, timeout);
        var token = limited.Token;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (revalidate) request.SetBrowserRequestCache(BrowserRequestCache.NoCache);
            using var response = await http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                return ApiResult<T>.Fail(
                    await ReadErrorAsync(response, token) ?? $"HTTP {status}", status);
            }
            var value = await read(response.Content, state, token);
            return new ApiResult<T>(true, value);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("GET {Url} failed: {Message}", url, ex.Message);
            return ApiResult<T>.Fail(ex.Message);
        }
        catch (JsonException ex)
        {
            logger.LogWarning("GET {Url} returned a malformed body: {Message}", url, ex.Message);
            return ApiResult<T>.Fail("malformed response");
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
    private static CancellationTokenSource Limited(CancellationToken ct, TimeSpan? timeout)
    {
        var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } limit) limited.CancelAfter(limit);
        return limited;
    }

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
        using var limited = Limited(ct, timeout);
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
        catch (Exception ex) when (IsUnwritable(ex)) { return fail(Unwritable(ex), null); }
    }

    // A stored resource may have text that is no valid Unicode, which a body
    // made from it cannot be written with.
    private static bool IsUnwritable(Exception ex) =>
        ex is InvalidOperationException or JsonException or ArgumentException;

    private static string Unwritable(Exception ex) => $"the request could not be made: {ex.Message}";

    /// <summary><paramref name="body"/> as it goes to the server; a failure
    /// when it cannot be written.</summary>
    public static ApiResult<JsonElement> Body(object body)
    {
        try { return ApiResult<JsonElement>.Ok(JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web)); }
        catch (Exception ex) when (IsUnwritable(ex)) { return ApiResult<JsonElement>.Fail(Unwritable(ex)); }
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
        HttpClient http, string url, object body, CancellationToken ct = default, TimeSpan? timeout = null)
        => SendAsync(token => http.PostAsJsonAsync(url, body, token), ct, timeout);

    /// <summary>
    /// PUTs a JSON body. <paramref name="options"/> overrides the
    /// <c>System.Net.Http.Json</c> web defaults for bodies that need
    /// e.g. null-omission.
    /// </summary>
    public static Task<ApiResult> PutAsync(
        HttpClient http, string url, object body, CancellationToken ct = default,
        JsonSerializerOptions? options = null)
        => SendAsync(token => options is null
            ? http.PutAsJsonAsync(url, body, token)
            : http.PutAsync(url, JsonContent.Create(body, body.GetType(), options: options), token), ct);

    /// <summary>GETs one resource. <paramref name="read"/> makes it of the
    /// answer; null, or a <see cref="JsonException"/>, when it cannot be one.
    /// Failure policy is
    /// <see cref="GetJsonAsync{T}(HttpClient, string, ILogger, CancellationToken, JsonSerializerOptions?, TimeSpan?, bool)"/>'s.</summary>
    public static async Task<ApiResult<T>> GetResourceAsync<T>(
        HttpClient http, string url, ILogger logger, Func<JsonElement, T?> read, CancellationToken ct) where T : class
    {
        var r = await GetJsonAsync<JsonElement>(http, url, logger, ct);
        if (!r.Success) return ApiResult<T>.Fail(r.Error, r.StatusCode);
        T? resource = null;
        try { resource = read(r.Value); }
        catch (JsonException ex) { logger.LogWarning(ex, "[resources] malformed {Url}", url); }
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
        HttpClient http, string url, object body, Func<JsonElement, T?> read, CancellationToken ct) where T : class
    {
        var made = Body(body);
        if (!made.Success) return ResourceWriteResult<T>.Refused(made.Error!);
        if (read(made.Value) is not { } written)
            return ResourceWriteResult<T>.Refused("it would have no usable position");
        try
        {
            var r = await PutAsync(http, url, made.Value, ct);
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
    /// in <c>Value</c>. Handles both SK response shapes via
    /// <see cref="ParseCreatedId"/>; a 2xx response with an
    /// unparseable body is a failure because the caller has no id to
    /// do anything with.
    /// </summary>
    public static Task<ApiResult<string>> PostCreateAsync(
        HttpClient http, string url, object body, CancellationToken ct = default, TimeSpan? timeout = null)
        => SendCoreAsync(
            token => http.PostAsJsonAsync(url, body, token),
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
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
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
            catch (JsonException)
            {
                // Non-JSON body - trim and cap to keep a wild 4k
                // HTML error page from blowing a toast popover.
                return body.Length > 200 ? body[..200] : body;
            }
        }
        // Narrow to the genuine network / IO failure modes so an
        // unrelated bug still surfaces. The caller already has the
        // status code, which becomes the error text when the body
        // can't be read.
        catch (HttpRequestException) { }
        catch (System.IO.IOException) { }
        catch (OperationCanceledException) { }
        return null;
    }

    /// <summary>
    /// Parses the id of a just-created resource from the POST response
    /// body. SignalK servers use two historical shapes, picked per
    /// version/plugin combination, and our clients have to tolerate
    /// both:
    ///
    /// <list type="bullet">
    ///   <item><description>Bare JSON string: <c>"abc-123"</c> -
    ///     older SK core.</description></item>
    ///   <item><description>Status envelope: <c>{"state":"COMPLETED",
    ///     "statusCode":201,"id":"abc-123"}</c> - newer SK / v2 REST.
    ///     </description></item>
    /// </list>
    ///
    /// A plain <c>body.Trim('"')</c> handles the first shape but yields
    /// the ENTIRE envelope as an "id" for the second, which breaks
    /// Delete (URL-encoded JSON in the path) and hides newly-saved
    /// resources from the Layers UI (the diff against prevIds matches
    /// nothing).
    /// </summary>
    public static string? ParseCreatedId(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.String)
                return root.GetString();
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("id", out var idEl) &&
                idEl.ValueKind == JsonValueKind.String)
                return idEl.GetString();
        }
        catch (JsonException)
        {
            // Fall through to bare-string trim below.
        }
        return body.Trim().Trim('"');
    }
}
