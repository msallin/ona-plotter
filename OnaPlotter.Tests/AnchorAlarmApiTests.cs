using System.Net;
using System.Text.Json;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// Wire-shape contract for the v2.0.0+ <see cref="AnchorAlarmApi"/>.
/// Pin URL + HTTP method + JSON body for every method so a future
/// rename or arg-shape drift breaks the test, not the helm trying
/// to drop anchor at sundown. Body assertions parse the JSON rather
/// than substring-matching.
/// </summary>
public class AnchorAlarmApiTests
{
    private static AnchorAlarmApi NewApi(HttpClient client) =>
        new(client, ApiTestHelpers.FixedBaseUrl());

    private sealed record CapturedRequest(string Method, string Url, string Body);

    private static (HttpClient client, List<CapturedRequest> log)
        CapturingClient(HttpStatusCode status = HttpStatusCode.OK, string responseBody = "{}")
    {
        var log = new List<CapturedRequest>();
        var client = ApiTestHelpers.MockClient(req =>
        {
            string body = req.Content?.ReadAsStringAsync().Result ?? "";
            log.Add(new CapturedRequest(req.Method.Method, req.RequestUri!.ToString(), body));
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseBody, System.Text.Encoding.UTF8, "application/json"),
            };
        });
        return (client, log);
    }

    private static HttpClient ThrowingClient(Exception toThrow) =>
        ApiTestHelpers.MockClient(_ => throw toThrow);

    // ---- DropAsync (POST /plugins/anchoralarm/dropAnchor) ----
    // Plugin reads current GPS internally; client doesn't ship lat/lon
    // (helm preferred this so the wire stays close to the plugin's
    // admin UI behaviour). Empty JSON body; maxRadius stays null
    // until step 2 lands.

    [Test]
    public async Task DropAsync_POSTs_PluginDropAnchorPath_With_EmptyBody()
    {
        var (client, log) = CapturingClient();
        var api = NewApi(client);

        var r = await api.DropAsync();

        await Assert.That(r.Success).IsTrue();
        await Assert.That(log.Count).IsEqualTo(1);
        await Assert.That(log[0].Method).IsEqualTo("POST");
        await Assert.That(log[0].Url)
            .IsEqualTo(ApiTestHelpers.TestBase + "/plugins/anchoralarm/dropAnchor");

        using var doc = JsonDocument.Parse(log[0].Body);
        await Assert.That(doc.RootElement.ValueKind).IsEqualTo(JsonValueKind.Object);
        int propCount = 0;
        foreach (var _ in doc.RootElement.EnumerateObject()) propCount++;
        await Assert.That(propCount).IsEqualTo(0);
    }

    [Test]
    [Arguments("drop", 404)] // the plugin is not installed: the toast asks for v2.0.0+
    [Arguments("drop", 403)] // a read-only role: the toast says permission denied
    [Arguments("raise", 405)]
    [Arguments("position", 403)]
    public async Task ARefusal_IsAFailureWithTheStatus(string call, int status)
    {
        var (client, _) = CapturingClient(status: (HttpStatusCode)status);

        var r = await CallAsync(NewApi(client), call);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.StatusCode).IsEqualTo(status);
    }

    private static Task<ApiResult> CallAsync(AnchorAlarmApi api, string call) => call switch
    {
        "drop" => api.DropAsync(),
        "raise" => api.RaiseAsync(),
        _ => api.SetPositionAsync(54.0, 11.0),
    };

    [Test]
    [Arguments("drop")]
    [Arguments("raise")]
    [Arguments("position")]
    public async Task ANetworkFailure_IsAFailureWithItsMessage(string call)
    {
        var client = ThrowingClient(new HttpRequestException("connection refused"));

        var r = await CallAsync(NewApi(client), call);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsNotNull();
        await Assert.That(r.Error!).Contains("connection refused");
    }

    // ---- SetMaxRadiusAsync (PUT navigation.anchor.maxRadius) ----

    [Test]
    public async Task SetMaxRadius_PUTs_AnchorMaxRadiusPath_With_Value_Number()
    {
        var (client, log) = CapturingClient();
        var api = NewApi(client);

        var r = await api.SetMaxRadiusAsync(50);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(log.Count).IsEqualTo(1);
        await Assert.That(log[0].Method).IsEqualTo("PUT");
        await Assert.That(log[0].Url)
            .IsEqualTo(ApiTestHelpers.TestBase + "/signalk/v1/api/vessels/self/navigation/anchor/maxRadius");

        using var doc = JsonDocument.Parse(log[0].Body);
        await Assert.That(doc.RootElement.TryGetProperty("value", out var value)).IsTrue();
        await Assert.That(value.ValueKind).IsEqualTo(JsonValueKind.Number);
        await Assert.That(value.GetRawText()).IsEqualTo("50");
    }

    [Test]
    public async Task SetMaxRadius_500_Returns_Failure()
    {
        // Plugin installed but threw (config bug, missing fudge factor,
        // exception inside the handler). r.Success=false; caller
        // toasts the server error envelope.
        var (client, _) = CapturingClient(
            status: HttpStatusCode.InternalServerError,
            responseBody: "{\"error\":\"depth source unavailable\"}");
        var api = NewApi(client);

        var r = await api.SetMaxRadiusAsync(50);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsNotNull();
        await Assert.That(r.Error!).Contains("depth source unavailable");
        await Assert.That(r.StatusCode).IsEqualTo(500);
    }

    [Test]
    [Arguments(0)] // sent as 0, not left out as a default value
    [Arguments(30.48)] // 100 ft, with every digit
    [Arguments(int.MaxValue)]
    [Arguments(-30)] // the plugin refuses it and the helm sees why: no silent clamp here
    public async Task SetMaxRadius_SendsTheValueAsItIs(double metres)
    {
        var (client, log) = CapturingClient();

        await NewApi(client).SetMaxRadiusAsync(metres);

        using var doc = JsonDocument.Parse(log[0].Body);
        var value = doc.RootElement.GetProperty("value");
        await Assert.That(value.ValueKind).IsEqualTo(JsonValueKind.Number);
        await Assert.That(value.GetDouble()).IsEqualTo(metres);
    }

    // ---- RaiseAsync (PUT navigation.anchor.position with null) ----

    [Test]
    public async Task RaiseAsync_PUTs_AnchorPositionPath_With_Null_Value()
    {
        // SK-spec way to clear an anchor: PUT navigation.anchor.position
        // with {value: null}. Plugin handler treats null as raise.
        // Pin the literal JSON null (not "null" string) so a refactor
        // that omits the value key fails here.
        var (client, log) = CapturingClient();
        var api = NewApi(client);

        var r = await api.RaiseAsync();

        await Assert.That(r.Success).IsTrue();
        await Assert.That(log[0].Method).IsEqualTo("PUT");
        await Assert.That(log[0].Url)
            .IsEqualTo(ApiTestHelpers.TestBase + "/signalk/v1/api/vessels/self/navigation/anchor/position");

        using var doc = JsonDocument.Parse(log[0].Body);
        await Assert.That(doc.RootElement.TryGetProperty("value", out var value)).IsTrue();
        await Assert.That(value.ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    // ---- SetPositionAsync (PUT navigation.anchor.position {lat,lon}) ----

    [Test]
    public async Task SetPosition_PUTs_AnchorPositionPath_With_PositionObject()
    {
        // Same path as raise but with a {latitude, longitude} value
        // object instead of null. Pin the SK position shape so a
        // refactor that swaps to {lat,lng} or a bare array breaks
        // here, not the helm dragging the pin onto the chain.
        var (client, log) = CapturingClient();
        var api = NewApi(client);

        var r = await api.SetPositionAsync(54.321, 11.234);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(log.Count).IsEqualTo(1);
        await Assert.That(log[0].Method).IsEqualTo("PUT");
        await Assert.That(log[0].Url)
            .IsEqualTo(ApiTestHelpers.TestBase + "/signalk/v1/api/vessels/self/navigation/anchor/position");

        using var doc = JsonDocument.Parse(log[0].Body);
        await Assert.That(doc.RootElement.TryGetProperty("value", out var value)).IsTrue();
        await Assert.That(value.ValueKind).IsEqualTo(JsonValueKind.Object);
        await Assert.That(value.GetProperty("latitude").GetDouble()).IsEqualTo(54.321);
        await Assert.That(value.GetProperty("longitude").GetDouble()).IsEqualTo(11.234);
    }
}
