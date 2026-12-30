using System.Net;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

internal static class ApiTestHelpers
{
    public const string TestBase = "http://test.local:3000";

    public static HttpClient MockClient(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
        new(new DelegateHandler(handler));

    public static HttpClient JsonClient(Func<HttpRequestMessage, string> bodyForRequest,
        HttpStatusCode status = HttpStatusCode.OK) =>
        MockClient(req =>
        {
            var body = bodyForRequest(req);
            return new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        });

    public static HttpClient NetworkDownClient() =>
        MockClient(_ => throw new HttpRequestException("DNS fail"));

    /// <summary>HttpClient's own timeout: a TaskCanceledException although the
    /// caller's token was never cancelled.</summary>
    public static HttpClient TimeoutClient() =>
        MockClient(_ => throw new TaskCanceledException("timeout"));

    public static HttpClient MalformedClient() => JsonClient(_ => "{ not json");

    /// <summary>A server a read gets nothing from, in each of the three ways.</summary>
    public static HttpClient[] FailingClients() => [NetworkDownClient(), TimeoutClient(), MalformedClient()];

    /// <summary>The chart API with the vector base map without an address, or as
    /// <paramref name="vectorBase"/> has it.</summary>
    public static ChartApi ChartApi(HttpClient http, OnaPlotter.Services.Map.VectorBaseMap? vectorBase = null) =>
        new(http, FixedBaseUrl(), vectorBase ?? VectorBase(new FakeSettings()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ChartApi>.Instance);

    /// <summary>The vector base map, started as <paramref name="settings"/> have it,
    /// without internet unless <paramref name="http"/> gives it.</summary>
    public static OnaPlotter.Services.Map.VectorBaseMap VectorBase(FakeSettings settings, HttpClient? http = null)
    {
        var map = new OnaPlotter.Services.Map.VectorBaseMap(settings, VectorAddress(settings, http));
        _ = map.StartAsync(CancellationToken.None);
        return map;
    }

    /// <summary>Where the vector tiles' address comes from, not started,
    /// without internet unless <paramref name="http"/> gives it.</summary>
    public static OnaPlotter.Services.Map.OpenFreeMapSource VectorAddress(FakeSettings? settings = null,
        HttpClient? http = null) => new(
        http ?? MockClient(_ => throw new HttpRequestException("no internet")), settings ?? new FakeSettings(),
        new FakeSignalkClient(),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<OnaPlotter.Services.Map.OpenFreeMapSource>.Instance,
        new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow));

    public static ISignalKBaseUrl FixedBaseUrl(string baseUrl = TestBase) => new FakeBaseUrl(baseUrl);

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(handler(request));
    }
}
