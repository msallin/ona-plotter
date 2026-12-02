using System.Net;
using System.Text.Json;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// Wire-shape contract for <see cref="CollisionAlertsApi"/>: the plugin's
/// PUT handler accepts exactly <c>{value: 1}</c> and <c>{value: 0}</c> on
/// the v1 path; a boolean body would be refused with a 400.
/// </summary>
public class CollisionAlertsApiTests
{
    private sealed record Captured(string Method, string Url, string Body);

    private static (CollisionAlertsApi api, List<Captured> log) Build(HttpStatusCode status = HttpStatusCode.OK)
    {
        var log = new List<Captured>();
        var client = ApiTestHelpers.MockClient(req =>
        {
            log.Add(new Captured(req.Method.Method, req.RequestUri!.ToString(),
                req.Content?.ReadAsStringAsync().Result ?? ""));
            return new HttpResponseMessage(status) { Content = new StringContent("{}") };
        });
        return (new CollisionAlertsApi(client, ApiTestHelpers.FixedBaseUrl()), log);
    }

    [Test]
    [Arguments(true, 1)]
    [Arguments(false, 0)]
    public async Task SetPaused_PUTs_NumericValue(bool paused, int expected)
    {
        var (api, log) = Build();

        var r = await api.SetPausedAsync(paused);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(log.Single().Method).IsEqualTo("PUT");
        await Assert.That(log[0].Url)
            .IsEqualTo(ApiTestHelpers.TestBase + "/signalk/v1/api/vessels/self/navigation/collisionAlerts/paused");
        using var doc = JsonDocument.Parse(log[0].Body);
        var value = doc.RootElement.GetProperty("value");
        await Assert.That(value.ValueKind).IsEqualTo(JsonValueKind.Number);
        await Assert.That(value.GetInt32()).IsEqualTo(expected);
        await Assert.That(doc.RootElement.EnumerateObject().Count()).IsEqualTo(1);
    }

    [Test]
    [Arguments(HttpStatusCode.Unauthorized, 401)]
    [Arguments(HttpStatusCode.Forbidden, 403)]
    [Arguments(HttpStatusCode.NotFound, 404)]
    public async Task SetPaused_Refused_ReportsFailureWithStatus(HttpStatusCode status, int code)
    {
        // Read-only login or plugin not installed: the caller tells the
        // helm the server's alarms stay on.
        var (api, _) = Build(status);

        var r = await api.SetPausedAsync(true);

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.StatusCode).IsEqualTo(code);
    }

    [Test]
    public async Task SetPaused_TransportFailure_ReportsFailure()
    {
        var api = new CollisionAlertsApi(
            ApiTestHelpers.MockClient(_ => throw new HttpRequestException("offline")),
            ApiTestHelpers.FixedBaseUrl());

        var r = await api.SetPausedAsync(true);

        await Assert.That(r.Success).IsFalse();
    }
}
