using System.Net;

namespace OnaPlotter.Services.Api;

/// <summary>The reasons for not sending a request that callers tell
/// apart.</summary>
public enum RefusalKind
{
    /// <summary>One that only the helm is told.</summary>
    Other,

    /// <summary>A Stop came first.</summary>
    Stopped,

    /// <summary>The course is not the one the request was meant for.</summary>
    CourseChanged,

    /// <summary>The route is the active one.</summary>
    Followed,
}

/// <summary>Why the app did not send a request.</summary>
/// <param name="Kind">What callers go by.</param>
/// <param name="Text">What the helm is told.</param>
public sealed record Refusal(RefusalKind Kind, string Text)
{
    /// <summary>A refusal nobody tells apart from another.</summary>
    public static Refusal Other(string text) => new(RefusalKind.Other, text);
}

/// <summary>
/// Outcome of a SignalK API mutation (Delete, Update, Set*). Wraps
/// a success flag with an optional server-provided error message so
/// every caller can render a specific failure reason rather than a
/// generic "operation failed" toast. One shape across every mutation
/// (deletes, course / autopilot state, radar control) so call-sites
/// don't have to switch between <c>if (!ok)</c>, <c>if (id == null)</c>,
/// and <c>if (!r.Success)</c>.
/// </summary>
/// <param name="Success">True iff the server returned a 2xx.</param>
/// <param name="Error">Server-provided error string when
/// available (e.g. "Control range value 12000 is not a legal
/// value" from the Radar API) or a short transport hint on
/// HttpRequestException. Null on success; may also be null on
/// failure if the response body had nothing parseable - callers
/// still know the operation failed from <see cref="Success"/>.</param>
/// <param name="StatusCode">HTTP status of the response, when one
/// arrived. Null when the call failed before getting a response
/// (network exception, cancellation). Lets callers distinguish
/// permission errors (401 / 403) from missing-endpoint errors
/// (404 / 405) for context-specific toasts - the helm sees
/// "permission denied" vs "plugin v2.0.0+ required" depending on
/// which actually failed.</param>
public sealed record ApiResult(bool Success, string? Error = null, int? StatusCode = null)
{
    /// <summary>Whether a request that failed with <paramref name="status"/>
    /// may have reached the server and been carried out: no answer came (null),
    /// or that of a proxy whose server did not answer it, or of one that
    /// stopped waiting.</summary>
    public static bool IsNoAnswer(int? status) =>
        status is null or 408 or (>= 502 and <= 504) or (>= 520 and <= 524);

    /// <summary>Whether the server may have done what was asked although this
    /// is a failure (<see cref="IsNoAnswer"/>).</summary>
    public bool IsOutcomeUnknown => !Success && IsNoAnswer(StatusCode);

    /// <summary>Why the request was not sent; null for one that was.</summary>
    public Refusal? Refusal { get; private init; }

    /// <summary>Singleton success. Allocation-free happy path.</summary>
    public static ApiResult Ok { get; } = new(true);

    /// <summary>Builds a failure result. Null or empty error becomes
    /// null on the record (normalised so consumers can write
    /// <c>?? "default message"</c>).</summary>
    public static ApiResult Fail(string? error = null, int? statusCode = null) =>
        new(false, string.IsNullOrWhiteSpace(error) ? null : error, statusCode);

    /// <summary>The answer to a request that was not sent. It has a status, for
    /// without one it would count as sent (<see cref="IsNoAnswer"/>).</summary>
    public static ApiResult NotSent(Refusal why) =>
        Fail(why.Text, (int)HttpStatusCode.Conflict) with { Refusal = why };

    /// <summary>Sends <paramref name="request"/>; an exception, also a
    /// cancellation, is a failure without an answer.</summary>
    internal static async Task<ApiResult> Try(Func<Task<ApiResult>> request)
    {
        try { return await request(); }
        catch (Exception ex) { return Fail(ex.Message); }
    }
}

/// <summary>
/// Outcome of an API operation that returns a value on success
/// (typically a freshly-created resource id, occasionally a full
/// DTO). Same success / error conventions as <see cref="ApiResult"/>
/// plus a <see cref="Value"/> payload present on success.
/// </summary>
/// <typeparam name="T">Payload type. For resource creates this is
/// usually <c>string</c> (the new id); for reads that want error
/// detail it might be a DTO.</typeparam>
/// <param name="StatusCode">HTTP status of a failure's response: that of a
/// refusal, or 200 for an answer that cannot be used
/// (<see cref="IsUnreadable"/>). Null on success and on failures without a
/// usable response.</param>
public sealed record ApiResult<T>(bool Success, T? Value = default, string? Error = null, int? StatusCode = null)
{
    public static ApiResult<T> Ok(T value) => new(true, value);

    public static ApiResult<T> Fail(string? error = null, int? statusCode = null) =>
        new(false, default, string.IsNullOrWhiteSpace(error) ? null : error, statusCode);

    /// <summary>A failure although the server answered: not with what was asked
    /// for.</summary>
    public static ApiResult<T> Unreadable(string error) => Fail(error, (int)HttpStatusCode.OK);

    /// <summary>Whether the server answered, but not with what was asked for
    /// (<see cref="Unreadable"/>): asking again at once does not help.</summary>
    public bool IsUnreadable => !Success && StatusCode == (int)HttpStatusCode.OK;
}
