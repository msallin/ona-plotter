using System.Net;
using System.Text;
using OnaPlotter.Services.Bench;

namespace OnaPlotter.Services.Api;

/// <summary>Outcome of <see cref="BenchResultApi.PostAsync"/>.</summary>
public enum BenchPostOutcome
{
    Posted,
    /// <summary>401 / 403: application data needs a signed-in user.</summary>
    NotSignedIn,
    /// <summary>Any other failure (no server, another status).</summary>
    Failed,
}

/// <summary>
/// Posts a bench result to the Signal K server's application data, so a
/// run on the helm iPad (no console, no file system worth the name) can be
/// collected from a desk afterwards:
/// <c>POST /signalk/v1/applicationData/user/onaplotter-bench/1.0/&lt;stem&gt;</c>
/// with the result as the body, under the signed-in user. Read them all
/// back with <c>GET /signalk/v1/applicationData/user/onaplotter-bench/1.0</c>
/// (same login), one key per run (<see cref="BenchResultFile.StemOf"/>).
/// </summary>
public sealed class BenchResultApi
{
    public const string AppId = "onaplotter-bench";
    public const string AppVersion = "1.0";

    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;

    public BenchResultApi(HttpClient http, ISignalKBaseUrl baseUrl)
    {
        _http = http;
        _baseUrl = baseUrl;
    }

    public static string PathOf(BenchResult result)
        => $"/signalk/v1/applicationData/user/{AppId}/{AppVersion}/{Uri.EscapeDataString(BenchResultFile.StemOf(result))}";

    /// <summary><paramref name="json"/> is the result as the helm copies it
    /// (with any hand-entered process memory), posted verbatim.</summary>
    public async Task<BenchPostOutcome> PostAsync(BenchResult result, string json, CancellationToken ct = default)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        try
        {
            using var response = await _http.PostAsync(_baseUrl.Combine(PathOf(result)), content, ct);
            if (response.IsSuccessStatusCode) return BenchPostOutcome.Posted;
            return response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? BenchPostOutcome.NotSignedIn
                : BenchPostOutcome.Failed;
        }
        catch (HttpRequestException) { return BenchPostOutcome.Failed; }
        // The shared client's 8 s timeout, not a caller cancellation.
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return BenchPostOutcome.Failed; }
    }
}
