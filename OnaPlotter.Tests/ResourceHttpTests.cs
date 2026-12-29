using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the shared failure policy in <see cref="ResourceHttp"/>
/// and the API clients that go through it. Every read and write must turn a
/// non-2xx, a transport failure, an HttpClient timeout or a malformed
/// body into a failed result (never an exception into Blazor's
/// renderer); only a caller-initiated cancel may propagate.
/// </summary>
public partial class ResourceHttpTests
{
    private const string Url = ApiTestHelpers.TestBase + "/x";

    private sealed record Dto(string? Name, int Count);

    // As the app's REST context reads: names in any case.
    [JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(Dto))]
    [JsonSerializable(typeof(Dictionary<string, Dto>))]
    [JsonSerializable(typeof(string))]
    private sealed partial class TestJsonContext : JsonSerializerContext;

    /// <summary>Simulates HttpClient's internal timeout: the handler
    /// throws a TaskCanceledException although the caller's token was
    /// never cancelled.</summary>
    private static HttpClient TimeoutClient() =>
        ApiTestHelpers.MockClient(_ => throw new TaskCanceledException("timeout"));

    private static HttpClient NetworkDownClient() =>
        ApiTestHelpers.MockClient(_ => throw new HttpRequestException("DNS fail"));

    private static HttpClient MalformedClient() =>
        ApiTestHelpers.JsonClient(_ => "{ not json");

    // --- GetTextAsync -----------------------------------------------

    [Test]
    public async Task GetText_2xx_ReturnsRawBody_EvenWhenNotJson()
    {
        // /signalk/v1/api/self on some servers: a bare, unquoted URN.
        var http = ApiTestHelpers.JsonClient(_ => "urn:mrn:imo:mmsi:261006533");

        var r = await ResourceHttp.GetTextAsync(http, Url, NullLogger.Instance);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Value).IsEqualTo("urn:mrn:imo:mmsi:261006533");
    }

    [Test]
    public async Task GetText_404_FailsWithStatus()
    {
        var http = ApiTestHelpers.JsonClient(_ => "", HttpStatusCode.NotFound);

        var r = await ResourceHttp.GetTextAsync(http, Url, NullLogger.Instance);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.StatusCode).IsEqualTo(404);
    }

    [Test]
    public async Task GetText_TransportFailure_FailsAndLogsWarning()
    {
        var logger = new RecordingLogger<ResourceHttpTests>();

        var r = await ResourceHttp.GetTextAsync(NetworkDownClient(), Url, logger);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.StatusCode).IsNull();
        await Assert.That(logger.Entries.Single().Level)
            .IsEqualTo(Microsoft.Extensions.Logging.LogLevel.Warning);
    }

    [Test]
    public async Task GetText_Timeout_FailsWithoutThrowing()
    {
        var r = await ResourceHttp.GetTextAsync(TimeoutClient(), Url, NullLogger.Instance);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("request timed out");
    }

    // --- GetJsonAsync<T> -------------------------------------------

    [Test]
    public async Task GetJson_2xx_DeserialisesCaseInsensitively()
    {
        var http = ApiTestHelpers.JsonClient(_ => """{"name":"a","count":3}""");

        var r = await ResourceHttp.GetJsonAsync(http, Url, NullLogger.Instance, TestJsonContext.Default.Dto);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Value).IsEqualTo(new Dto("a", 3));
        await Assert.That(r.StatusCode).IsNull();
    }

    [Test]
    public async Task GetJson_NullBody_IsSuccessWithNullValue()
    {
        var http = ApiTestHelpers.JsonClient(_ => "null");

        var r = await ResourceHttp.GetJsonAsync(http, Url, NullLogger.Instance, TestJsonContext.Default.Dto);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Value).IsNull();
    }

    [Test]
    [Arguments(HttpStatusCode.NotFound)]
    [Arguments(HttpStatusCode.Unauthorized)]
    [Arguments(HttpStatusCode.InternalServerError)]
    public async Task GetJson_Non2xx_FailsWithStatusCode(HttpStatusCode status)
    {
        var http = ApiTestHelpers.MockClient(_ => new HttpResponseMessage(status));

        var r = await ResourceHttp.GetJsonAsync(http, Url, NullLogger.Instance, TestJsonContext.Default.Dto);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.StatusCode).IsEqualTo((int)status);
        await Assert.That(r.Error).IsEqualTo($"HTTP {(int)status}");
    }

    [Test]
    public async Task GetJson_Non2xx_SurfacesServerErrorEnvelope()
    {
        var http = ApiTestHelpers.JsonClient(
            _ => """{"state":"FAILED","statusCode":400,"message":"bad bbox"}""",
            HttpStatusCode.BadRequest);

        var r = await ResourceHttp.GetJsonAsync(http, Url, NullLogger.Instance, TestJsonContext.Default.Dto);

        await Assert.That(r.Error).IsEqualTo("bad bbox");
        await Assert.That(r.StatusCode).IsEqualTo(400);
    }

    [Test]
    public async Task GetJson_NetworkFailure_FailsWithoutStatus()
    {
        var r = await ResourceHttp.GetJsonAsync(NetworkDownClient(), Url, NullLogger.Instance, TestJsonContext.Default.Dto);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.StatusCode).IsNull();
        await Assert.That(r.Error).IsEqualTo("DNS fail");
    }

    [Test]
    public async Task GetJson_HttpClientTimeout_Fails()
    {
        var r = await ResourceHttp.GetJsonAsync(TimeoutClient(), Url, NullLogger.Instance, TestJsonContext.Default.Dto);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("request timed out");
    }

    [Test]
    public async Task GetJson_MalformedBody_Fails()
    {
        var r = await ResourceHttp.GetJsonAsync(MalformedClient(), Url, NullLogger.Instance, TestJsonContext.Default.Dto);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("malformed response");
    }

    [Test]
    public async Task GetJson_CallerCancel_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var http = ApiTestHelpers.MockClient(_ =>
        {
            cts.Cancel();
            throw new TaskCanceledException();
        });

        await Assert.That(async () =>
                await ResourceHttp.GetJsonAsync(http, Url, NullLogger.Instance, TestJsonContext.Default.Dto, cts.Token))
            .Throws<OperationCanceledException>();
    }

    // --- GetJsonAsync with a parse callback -------------------------

    [Test]
    public async Task GetJsonParse_RunsParserOnRoot()
    {
        var http = ApiTestHelpers.JsonClient(_ => "[1,2,3]");

        var r = await ResourceHttp.GetJsonAsync(http, Url, NullLogger.Instance,
            static root => root.GetArrayLength());

        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Value).IsEqualTo(3);
    }

    [Test]
    public async Task GetJsonParse_ParserJsonException_IsMalformed()
    {
        var http = ApiTestHelpers.JsonClient(_ => "{}");

        var r = await ResourceHttp.GetJsonAsync<int>(http, Url, NullLogger.Instance,
            static _ => throw new JsonException("unexpected shape"));

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("malformed response");
    }

    // What JsonElement.GetString throws for text that is no valid Unicode.
    private static int Unreadable(JsonElement _) => throw new InvalidOperationException("lone surrogate");

    [Test]
    public async Task GetJsonParse_ParserCannotReadText_IsMalformed()
    {
        var http = ApiTestHelpers.JsonClient(_ => "{}");

        var r = await ResourceHttp.GetJsonAsync(http, Url, NullLogger.Instance, Unreadable);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("malformed response");
    }

    [Test]
    public async Task GetResource_UnreadableText_IsMalformed()
    {
        var http = ApiTestHelpers.JsonClient(_ => "{}");

        var r = await ResourceHttp.GetResourceAsync<string>(http, Url, NullLogger.Instance,
            static json => Unreadable(json).ToString(), CancellationToken.None);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("malformed response");
        await Assert.That(r.StatusCode).IsEqualTo(200);
    }

    [Test]
    public async Task GetText_ErrorTextThatIsNoValidUnicode_IsGivenAsItCame()
    {
        const string body = """{"message":"\ud800"}""";
        var http = ApiTestHelpers.JsonClient(_ => body, HttpStatusCode.BadRequest);

        var r = await ResourceHttp.GetTextAsync(http, Url, NullLogger.Instance);

        await Assert.That(r.Error).IsEqualTo(body);
        await Assert.That(r.StatusCode).IsEqualTo(400);
    }

    [Test]
    public async Task GetText_ErrorOfAnUnknownCharset_IsToldByItsStatus()
    {
        var http = ApiTestHelpers.MockClient(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new ByteArrayContent("down"u8.ToArray()) };
            response.Content.Headers.TryAddWithoutValidation("Content-Type", "text/plain; charset=nonsense");
            return response;
        });

        var r = await ResourceHttp.GetTextAsync(http, Url, NullLogger.Instance);

        await Assert.That(r.Error).IsEqualTo("HTTP 502");
        await Assert.That(r.StatusCode).IsEqualTo(502);
    }

    [Test]
    public async Task GetJsonParse_EmptyBody_IsMalformed()
    {
        var http = ApiTestHelpers.JsonClient(_ => "");

        var r = await ResourceHttp.GetJsonAsync(http, Url, NullLogger.Instance,
            static root => root.ValueKind);

        await Assert.That(r.Success).IsFalse();
    }

    // --- GetDictAsync ----------------------------------------------

    [Test]
    public async Task GetDict_AnyFailure_ReturnsNull()
    {
        await Assert.That(await ResourceHttp.GetDictAsync(NetworkDownClient(), Url, NullLogger.Instance, TestJsonContext.Default.DictionaryStringDto)).IsNull();
        await Assert.That(await ResourceHttp.GetDictAsync(TimeoutClient(), Url, NullLogger.Instance, TestJsonContext.Default.DictionaryStringDto)).IsNull();
        await Assert.That(await ResourceHttp.GetDictAsync(MalformedClient(), Url, NullLogger.Instance, TestJsonContext.Default.DictionaryStringDto)).IsNull();
        var notFound = ApiTestHelpers.MockClient(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        await Assert.That(await ResourceHttp.GetDictAsync(notFound, Url, NullLogger.Instance, TestJsonContext.Default.DictionaryStringDto)).IsNull();
    }

    // --- Clients that read through the policy ----------------------

    [Test]
    public async Task ChartApi_TransportTimeoutOrMalformed_FallsBackToBuiltIns()
    {
        // The helm must keep the built-in basemaps whatever the SK
        // server does; a timeout or a garbage body must not escape.
        foreach (var http in new[] { NetworkDownClient(), TimeoutClient(), MalformedClient() })
        {
            var api = ApiTestHelpers.ChartApi(http);
            var charts = await api.GetAllAsync();
            await Assert.That(charts.Count).IsEqualTo(api.BuiltIns.Count);
        }
    }

    [Test]
    public async Task ChartApi_ServerError_FallsBackToBuiltIns()
    {
        var http = ApiTestHelpers.MockClient(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        var api = ApiTestHelpers.ChartApi(http);

        var charts = await api.GetAllAsync();

        await Assert.That(charts.Count).IsEqualTo(api.BuiltIns.Count);
    }

    [Test]
    public async Task RouteApi_GetGeometry_TransportTimeoutOrMalformed_Fails()
    {
        foreach (var http in new[] { NetworkDownClient(), TimeoutClient(), MalformedClient() })
        {
            var api = new RouteApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);
            await Assert.That((await api.GetGeometryAsync("/resources/routes/abc")).Success).IsFalse();
        }
    }

    [Test]
    public async Task PathApi_FlattensTree_AndFailsToEmpty()
    {
        var ok = new PathApi(
            ApiTestHelpers.JsonClient(_ => """{"navigation":{"speedOverGround":{"value":3.1}}}"""),
            ApiTestHelpers.FixedBaseUrl(), NullLogger<PathApi>.Instance);
        await Assert.That(await ok.GetAvailablePathsAsync()).Contains("navigation.speedOverGround");

        foreach (var http in new[] { NetworkDownClient(), TimeoutClient(), MalformedClient() })
        {
            var api = new PathApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<PathApi>.Instance);
            await Assert.That(await api.GetAvailablePathsAsync()).IsEmpty();
        }
    }

    [Test]
    public async Task TrackApi_TransportTimeoutOrMalformed_IsAFailure()
    {
        foreach (var http in new[] { NetworkDownClient(), TimeoutClient(), MalformedClient() })
        {
            var api = new TrackApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<TrackApi>.Instance);
            await Assert.That((await api.GetServerTrackPointsAsync(null, null, TimeSpan.FromHours(1), TimeSpan.FromSeconds(30))).Success).IsFalse();
        }
    }

    [Test]
    public async Task RadarApi_Reads_TransportTimeoutOrMalformed_DegradeToNull()
    {
        // A failed list read is null (not an empty list) so the radar
        // manager keeps the radars and overlays it has.
        foreach (var http in new[] { NetworkDownClient(), TimeoutClient(), MalformedClient() })
        {
            var api = new RadarApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RadarApi>.Instance, TimeProvider.System);
            await Assert.That(await api.GetAllAsync()).IsNull();
            await Assert.That(await api.GetStateAsync("r1")).IsNull();
            await Assert.That(await api.GetCapabilitiesAsync("r1")).IsNull();
        }
    }

    [Test]
    public async Task RadarApi_SetControl_PutsWithoutNullFields_AndSurfacesServerError()
    {
        // Mayara rejects bodies carrying "auto":null etc. with HTTP 400,
        // so the PUT body must omit unset optional fields.
        string? body = null;
        HttpMethod? method = null;
        string? url = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            method = req.Method;
            url = req.RequestUri!.ToString();
            body = req.Content!.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"success":false,"error":"Control range value 12000 is not a legal value","controlId":"range"}"""),
            };
        });
        var api = new RadarApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RadarApi>.Instance, TimeProvider.System);
        var value = new ControlValue { Value = JsonDocument.Parse("12000").RootElement };

        var r = await api.SetControlAsync("r1", "range", value);

        await Assert.That(method).IsEqualTo(HttpMethod.Put);
        await Assert.That(url).IsEqualTo(ApiTestHelpers.TestBase + SignalKUrls.RadarControl("r1", "range"));
        await Assert.That(body).IsEqualTo("""{"value":12000}""");
        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("Control range value 12000 is not a legal value");
        await Assert.That(r.StatusCode).IsEqualTo(400);
    }

    [Test]
    public async Task BuddyListApi_Add_PostsUrnAndName()
    {
        string? body = null;
        HttpMethod? method = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            method = req.Method;
            body = req.Content!.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = new BuddyListApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<BuddyListApi>.Instance);

        var r = await api.AddAsync("urn:mrn:imo:mmsi:338246284", "Morning Star");

        await Assert.That(r.Success).IsTrue();
        await Assert.That(method).IsEqualTo(HttpMethod.Post);
        await Assert.That(body).IsEqualTo("""{"urn":"urn:mrn:imo:mmsi:338246284","name":"Morning Star"}""");
    }

    // --- Write methods share one failure policy ------------------------

    private static Task<ApiResult> Write(string verb, HttpClient http, CancellationToken ct = default) => verb switch
    {
        "DELETE" => ResourceHttp.DeleteAsync(http, Url, ct),
        "POST" => ResourceHttp.PostAsync(http, Url, new() { ["a"] = 1 }, ct),
        _ => ResourceHttp.PutAsync(http, Url, new() { ["a"] = 1 }, ct),
    };

    [Test]
    [Arguments("DELETE")]
    [Arguments("POST")]
    [Arguments("PUT")]
    public async Task Write_2xx_IsOk(string verb)
    {
        var http = ApiTestHelpers.MockClient(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await Assert.That((await Write(verb, http)).Success).IsTrue();
    }

    [Test]
    [Arguments("DELETE")]
    [Arguments("POST")]
    [Arguments("PUT")]
    public async Task Write_Non2xx_FailsWithServerErrorAndStatus(string verb)
    {
        var http = ApiTestHelpers.JsonClient(
            _ => """{"error":"nope"}""", HttpStatusCode.Forbidden);

        var r = await Write(verb, http);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("nope");
        await Assert.That(r.StatusCode).IsEqualTo(403);
    }

    [Test]
    [Arguments("DELETE")]
    [Arguments("POST")]
    [Arguments("PUT")]
    public async Task Write_NetworkFailureAndTimeout_FailWithoutStatus(string verb)
    {
        var down = await Write(verb, NetworkDownClient());
        var slow = await Write(verb, TimeoutClient());

        await Assert.That(down.Error).IsEqualTo("DNS fail");
        await Assert.That(down.StatusCode).IsNull();
        await Assert.That(slow.Error).IsEqualTo("request timed out");
        await Assert.That(slow.StatusCode).IsNull();
    }

    [Test]
    [Arguments("DELETE")]
    [Arguments("POST")]
    [Arguments("PUT")]
    public async Task Write_CallerCancel_Propagates(string verb)
    {
        using var cts = new CancellationTokenSource();
        var http = ApiTestHelpers.MockClient(_ =>
        {
            cts.Cancel();
            throw new TaskCanceledException("caller cancelled", null, cts.Token);
        });

        await Assert.That(async () => await Write(verb, http, cts.Token)).Throws<OperationCanceledException>();
    }

    /// <summary>Answers only when the request is given up. The bounded
    /// wait fails the test instead of hanging it.</summary>
    private sealed class SilentHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static async Task<(bool Success, string? Error, int? Status)> Limited(string call, TimeSpan timeout, CancellationToken ct)
    {
        using var http = new HttpClient(new SilentHandler());
        if (call is "DELETE" or "POST")
        {
            var r = call == "POST"
                ? await ResourceHttp.PostAsync(http, Url, new() { ["a"] = 1 }, ct, timeout)
                : await ResourceHttp.DeleteAsync(http, Url, ct, timeout);
            return (r.Success, r.Error, r.StatusCode);
        }
        var v = call switch
        {
            "create" => await ResourceHttp.PostCreateAsync(http, Url, new() { ["a"] = 1 }, ct, timeout),
            "parse" => await ResourceHttp.GetJsonAsync(http, Url, NullLogger.Instance, static e => e.GetRawText(), ct, timeout),
            _ => await ResourceHttp.GetJsonAsync(http, Url, NullLogger.Instance, TestJsonContext.Default.String, ct, timeout),
        };
        return (v.Success, v.Error, v.StatusCode);
    }

    [Test]
    [Arguments("DELETE")]
    [Arguments("POST")]
    [Arguments("create")]
    [Arguments("GET")]
    [Arguments("parse")]
    public async Task A_Call_With_A_Timeout_Fails_When_It_Is_Over_And_Still_Obeys_The_Caller(string call)
    {
        var slow = await Limited(call, TimeSpan.FromMilliseconds(20), CancellationToken.None);

        await Assert.That(slow.Success).IsFalse();
        await Assert.That(slow.Error).StartsWith("request timed out after");
        await Assert.That(slow.Status).IsNull();
        await Assert.That(async () => await Limited(call, TimeSpan.FromMinutes(1), new CancellationToken(true)))
            .Throws<OperationCanceledException>();
    }

    /// <summary>A body that never comes; <paramref name="onRead"/> runs when
    /// it is waited for. The bounded wait fails the test instead of hanging
    /// it.</summary>
    private sealed class HangingContent(Action onRead) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            onRead();
            return Task.Delay(Timeout.InfiniteTimeSpan, ct).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static HttpClient HangingErrorClient(Action onRead) => ApiTestHelpers.MockClient(
        _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new HangingContent(onRead) });

    [Test]
    public async Task A_Cancel_While_An_Error_Text_Is_Awaited_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var http = HangingErrorClient(cts.Cancel);

        await Assert.That(async () => await ResourceHttp.DeleteAsync(http, Url, cts.Token))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task An_Error_Text_That_Does_Not_Come_Is_A_Timeout()
    {
        var r = await ResourceHttp.DeleteAsync(HangingErrorClient(static () => { }), Url,
            timeout: TimeSpan.FromMilliseconds(20));

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).StartsWith("request timed out after");
    }

    // --- PostCreateAsync -------------------------------------------------

    [Test]
    public async Task PostCreate_ReturnsTheCreatedId()
    {
        var http = ApiTestHelpers.JsonClient(
            _ => """{"state":"COMPLETED","statusCode":201,"id":"abc"}""", HttpStatusCode.Created);

        var r = await ResourceHttp.PostCreateAsync(http, Url, new() { ["a"] = 1 });

        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Value).IsEqualTo("abc");
    }

    [Test]
    public async Task PostCreate_2xxWithoutId_Fails()
    {
        var http = ApiTestHelpers.MockClient(_ => new HttpResponseMessage(HttpStatusCode.Created));

        var r = await ResourceHttp.PostCreateAsync(http, Url, new() { ["a"] = 1 });

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("server accepted the create but returned no id");
    }

    private static Task<ApiResult<string>> Created(string answer)
    {
        var http = ApiTestHelpers.JsonClient(_ => answer, HttpStatusCode.Created);
        return ResourceHttp.PostCreateAsync(http, Url, new() { ["a"] = 1 });
    }

    [Test]
    [Arguments("\"a\"")]
    [Arguments("a")]
    [Arguments(" a\n")]
    public async Task PostCreate_TheIdAloneIsTheId(string answer)
    {
        await Assert.That((await Created(answer)).Value).IsEqualTo("a");
    }

    [Test]
    [Arguments("{}")]
    [Arguments("[]")]
    [Arguments("null")]
    [Arguments("\"\"")]
    [Arguments("{\"id\":1}")]
    [Arguments("{\"id\":\"\"}")]
    [Arguments("{\"id\":\"\\ud800\"}")]
    [Arguments("{\"state\":\"COMPLETED\"}")]
    public async Task PostCreate_JsonWithoutAnId_Fails(string answer)
    {
        var r = await Created(answer);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("server accepted the create but returned no id");
    }

    [Test]
    public async Task PostCreate_Non2xx_FailsWithServerErrorAndStatus()
    {
        var http = ApiTestHelpers.JsonClient(
            _ => """{"state":"FAILED","statusCode":401,"message":"login required"}""",
            HttpStatusCode.Unauthorized);

        var r = await ResourceHttp.PostCreateAsync(http, Url, new() { ["a"] = 1 });

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("login required");
        await Assert.That(r.StatusCode).IsEqualTo(401);
    }

    [Test]
    public async Task PostCreate_NetworkFailureAndTimeout_FailWithoutStatus()
    {
        var down = await ResourceHttp.PostCreateAsync(NetworkDownClient(), Url, new() { ["a"] = 1 });
        var slow = await ResourceHttp.PostCreateAsync(TimeoutClient(), Url, new() { ["a"] = 1 });

        await Assert.That(down.Error).IsEqualTo("DNS fail");
        await Assert.That(down.StatusCode).IsNull();
        await Assert.That(slow.Error).IsEqualTo("request timed out");
        await Assert.That(slow.StatusCode).IsNull();
    }
}
