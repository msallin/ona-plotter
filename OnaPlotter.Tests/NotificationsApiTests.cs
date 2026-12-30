using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the wire shape of every verb on <see cref="NotificationsApi"/>.
/// The HTTP client is mocked so each test asserts on the exact method,
/// URL, and body the SignalK v2 server expects - regression guard
/// against a refactor or copy-paste accidentally hitting v1 paths,
/// dropping the JSON body, or mis-encoding an id with special characters.
/// </summary>
public class NotificationsApiTests
{
    [Test]
    public async Task Acknowledge_PostsEmptyBodyToCanonicalUrl()
    {
        // V2 spec: POST /signalk/v2/api/notifications/{id}/acknowledge
        // with an empty JSON object body. The server's content-type
        // check rejects a missing body even on a no-arg action.
        HttpMethod? capturedMethod = null;
        string? capturedUrl = null;
        string? capturedBody = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedMethod = req.Method;
            capturedUrl = req.RequestUri?.AbsoluteUri;
            capturedBody = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        var r = await api.AcknowledgeAsync("550e8400-e29b-41d4-a716-446655440000");

        await Assert.That(r.Success).IsTrue();
        await Assert.That(capturedMethod).IsEqualTo(HttpMethod.Post);
        await Assert.That(capturedUrl).EndsWith(
            "/signalk/v2/api/notifications/550e8400-e29b-41d4-a716-446655440000/acknowledge");
        await Assert.That(capturedBody).IsEqualTo("{}");
    }

    [Test]
    public async Task Silence_PostsToSilenceEndpoint()
    {
        HttpMethod? capturedMethod = null;
        string? capturedUrl = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedMethod = req.Method;
            capturedUrl = req.RequestUri?.AbsoluteUri;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        var r = await api.SilenceAsync("anchor-uuid-1");

        await Assert.That(r.Success).IsTrue();
        await Assert.That(capturedMethod).IsEqualTo(HttpMethod.Post);
        await Assert.That(capturedUrl).EndsWith(
            "/signalk/v2/api/notifications/anchor-uuid-1/silence");
    }

    [Test]
    public async Task Raise_PostsPathAndValueEnvelope()
    {
        // The v2 raise contract is { path, value } where value is the
        // SignalK notification payload (state / method / message). The
        // server derives the id from (context, path, $source), so
        // re-raising the same path overlays the existing entry. This
        // is what makes publishing client alarms for cross-plotter
        // sync work without the client tracking ids itself.
        string? capturedUrl = null;
        string? capturedBody = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedUrl = req.RequestUri?.AbsoluteUri;
            capturedBody = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("\"new-id-42\"")
            };
        });
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        var body = new NotificationPayload(
            State: "alarm",
            Method: ["visual", "sound"],
            Message: "Wind shifted 30 degrees");
        var r = await api.RaiseAsync("notifications.environment.wind.shift", body);

        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Value).IsEqualTo("new-id-42");
        await Assert.That(capturedUrl).EndsWith("/signalk/v2/api/notifications");
        await Assert.That(capturedBody).IsNotNull();
        await Assert.That(capturedBody).Contains("\"path\":\"notifications.environment.wind.shift\"");
        await Assert.That(capturedBody).Contains("\"state\":\"alarm\"");
        await Assert.That(capturedBody).Contains("\"message\":\"Wind shifted 30 degrees\"");
        // Method array round-trips as an array, not a comma-string. The
        // server validates with strict typing; a stringified list 400s.
        await Assert.That(capturedBody).Contains("\"method\":[\"visual\",\"sound\"]");
        // The server reads state and message from the top level and
        // rejects a body that nests them under `value`.
        using var json = System.Text.Json.JsonDocument.Parse(capturedBody!);
        var root = json.RootElement;
        await Assert.That(root.TryGetProperty("value", out _)).IsFalse();
        await Assert.That(root.GetProperty("state").GetString()).IsEqualTo("alarm");
        await Assert.That(root.GetProperty("message").GetString()).IsEqualTo("Wind shifted 30 degrees");
        await Assert.That(root.GetProperty("method").GetArrayLength()).IsEqualTo(2);
    }

    [Test]
    [Arguments(true, false, """{"position":{"latitude":54.5,"longitude":10.2}}""")]
    [Arguments(false, true, """{"tag":"t-1"}""")]
    [Arguments(true, true, """{"position":{"latitude":54.5,"longitude":10.2},"tag":"t-1"}""")]
    [Arguments(false, false, null)]
    public async Task Raise_SendsThePositionAndTheTagInData(bool hasPosition, bool hasTag, string? expected)
    {
        // The server overwrites a top-level position with the boat's own.
        string? capturedBody = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedBody = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("\"id\"") };
        });
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        await api.RaiseAsync("mob.a", new NotificationPayload("emergency", ["sound"], "MOB",
            hasPosition ? new(54.5, 10.2) : null, hasTag ? "t-1" : null));

        using var json = System.Text.Json.JsonDocument.Parse(capturedBody!);
        await Assert.That(json.RootElement.TryGetProperty("position", out _)).IsFalse();
        await Assert.That(json.RootElement.TryGetProperty("data", out var data) ? data.GetRawText() : null).IsEqualTo(expected);
    }

    // The list is the MOB recovery path: other casing reads alike, and a field
    // of the wrong type costs that field, not the list.
    [Test]
    [Arguments("""{ "path": "notifications.x", "value": { "position": { "latitude": "54° N", "longitude": 10.2 } } }""")]
    [Arguments("""{ "path": "notifications.x", "value": { "state": 5 } }""")]
    [Arguments("""{ "path": "notifications.x", "value": { "state": "\ud800" } }""")]
    [Arguments("null")]
    [Arguments("\"text\"")]
    public async Task ListActive_LeavesOutOnlyTheEntryItCannotRead(string bad)
    {
        // The MOB in the list is recovered from it after a reload.
        var http = ApiTestHelpers.JsonClient(_ => $$"""
            { "bad": {{bad}},
              "mob": { "path": "notifications.mob.a", "value": { "state": "emergency", "message": "MOB" } } }
            """);
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        var active = (await api.ListActiveAsync()).Value!;

        await Assert.That(active.Keys).IsEquivalentTo(["mob"]);
        await Assert.That(active["mob"].Value!.State).IsEqualTo("emergency");
    }

    [Test]
    [Arguments("""{ "tag": "t-1" }""", "t-1")]
    [Arguments("""{ "position": {} }""", null)]
    [Arguments("\"text\"", null)]
    [Arguments("null", null)]
    public async Task ListActive_ReadsTheTagOfARaise(string data, string? tag)
    {
        var http = ApiTestHelpers.JsonClient(_ => $$"""
            { "n1": { "path": "notifications.x", "value": { "state": "alarm", "data": {{data}} } } }
            """);
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        await Assert.That((await api.ListActiveAsync()).Value!["n1"].Value!.Tag).IsEqualTo(tag);
    }

    [Test]
    [Arguments(HttpStatusCode.NotFound, "Cannot GET", 404)]
    [Arguments(HttpStatusCode.OK, "null", 200)]
    public async Task ListActive_TellsAnAnswerWithoutAListFromNone(HttpStatusCode status, string body, int expected)
    {
        var http = ApiTestHelpers.MockClient(_ => new HttpResponseMessage(status) { Content = new StringContent(body) });
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        var list = await api.ListActiveAsync();

        await Assert.That((list.Success, list.StatusCode)).IsEqualTo((false, (int?)expected));
    }

    [Test]
    public async Task ListActive_ReadsAnyCasing_AndDropsOnlyAFieldOfTheWrongType()
    {
        var http = ApiTestHelpers.JsonClient(_ => """
            { "n1": { "Path": "notifications.mob.a",
                      "VALUE": { "State": "emergency", "Message": "MOB", "createdAt": { "at": 1 }, "location": 5,
                                 "Position": { "Latitude": 54.5, "longitude": 10.2 } } } }
            """);
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        var entry = (await api.ListActiveAsync()).Value!["n1"];

        await Assert.That((entry.Path, entry.Value!.State, entry.Value.Message))
            .IsEqualTo(("notifications.mob.a", "emergency", "MOB"));
        await Assert.That(entry.Value.Position).IsEqualTo(new NotificationPositionDto(54.5, 10.2));
        await Assert.That(entry.RawValue.GetProperty("State").GetString()).IsEqualTo("emergency");
        await Assert.That((entry.Value.CreatedAt, entry.Value.Location)).IsEqualTo(((DateTime?)null, (string?)null));
    }

    [Test]
    public async Task ListActive_KeepsAnEntryWhoseTextsAreNone()
    {
        var http = ApiTestHelpers.JsonClient(_ => """
            { "mob": { "path": "notifications.mob.a", "value": { "state": "emergency", "message": "\ud800", "location": "\ud800" } } }
            """);
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        var value = (await api.ListActiveAsync()).Value!["mob"].Value!;

        await Assert.That((value.State, value.Message, value.Location)).IsEqualTo(("emergency", (string?)null, (string?)null));
    }

    [Test]
    [Arguments(HttpStatusCode.OK, """{"value":{"state":"normal","message":"MOB","id":"x"},"$source":"notificationsApi"}""", "normal")]
    [Arguments(HttpStatusCode.OK, """{"value":null}""", null)]
    [Arguments(HttpStatusCode.NotFound, "<html>Cannot GET</html>", null)]
    [Arguments(HttpStatusCode.OK, """{"value":{"state":"\ud800"}}""", null)]
    public async Task ReadState_ReadsThePathOfThisVessel(HttpStatusCode status, string answer, string? state)
    {
        string? capturedUrl = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedUrl = req.RequestUri?.AbsoluteUri;
            return new HttpResponseMessage(status) { Content = new StringContent(answer) };
        });
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        var r = await api.ReadStateAsync("mob.550e8400-e29b-41d4-a716-446655440000");

        await Assert.That(capturedUrl).EndsWith(
            "/signalk/v1/api/vessels/self/notifications/mob/550e8400-e29b-41d4-a716-446655440000");
        await Assert.That(r.Success).IsEqualTo(state is not null);
        await Assert.That(r.Value).IsEqualTo(state);
    }

    [Test]
    public async Task Clear_DeletesNotificationById()
    {
        // DELETE clears the notification on the server (state -> normal,
        // 60s GC). Used by the publisher when the local rule that
        // raised a notification stops firing.
        HttpMethod? capturedMethod = null;
        string? capturedUrl = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedMethod = req.Method;
            capturedUrl = req.RequestUri?.AbsoluteUri;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        var r = await api.ClearAsync("anchor-uuid-1");

        await Assert.That(r.Success).IsTrue();
        await Assert.That(capturedMethod).IsEqualTo(HttpMethod.Delete);
        await Assert.That(capturedUrl).EndsWith("/signalk/v2/api/notifications/anchor-uuid-1");
    }

    [Test]
    public async Task Acknowledge_UrlEncodesIdsWithSpecialChars()
    {
        // Server-generated UUIDs are fine, but a rogue plugin could
        // theoretically supply an id containing a slash or space. The
        // URL builder must percent-encode so the path doesn't escape
        // the /notifications/ namespace.
        string? capturedUrl = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedUrl = req.RequestUri?.AbsoluteUri;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        await api.AcknowledgeAsync("id with/space");

        await Assert.That(capturedUrl).EndsWith(
            "/signalk/v2/api/notifications/id%20with%2Fspace/acknowledge");
    }

    [Test]
    public async Task Acknowledge_PropagatesServerFailure()
    {
        // A 404 (pre-2.21 server, or notification GC'd before the ack
        // landed) must surface as Success=false. The dismiss path
        // logs the result; a silent swallow would hide a real bug.
        var http = ApiTestHelpers.MockClient(req =>
            new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("Not Found")
            });
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        var r = await api.AcknowledgeAsync("missing");

        await Assert.That(r.Success).IsFalse();
    }

    [Test]
    public async Task Acknowledge_PropagatesNetworkException()
    {
        // HttpRequestException (DNS failure, connection refused, server
        // disappearing): ResourceHttp catches inside and returns Fail.
        // The plotter UI doesn't crash on a flaky helm-LAN.
        var http = ApiTestHelpers.MockClient(req => throw new HttpRequestException("nope"));
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        var r = await api.AcknowledgeAsync("anything");

        await Assert.That(r.Success).IsFalse();
    }

    [Test]
    public async Task Acknowledge_400_With_SkV2_ErrorEnvelope_SurfacesServerMessage()
    {
        // signalk-server's notifications router rejects ack on an
        // already-acked or non-acknowledgeable alarm with HTTP 400 +
        // the SK v2 standard envelope:
        //   {"state":"FAILED","statusCode":400,"message":"Alarm already acknowledged!"}
        // Without `message` parsing in ReadErrorAsync the helm saw a
        // bare "HTTP 400" in the log; with it, the server's exact
        // diagnostic surfaces. Pin both shape AND that the StatusCode
        // makes it to the ApiResult (the benign-rejection helper in
        // SignalKNotificationAcknowledger keys on it).
        var http = ApiTestHelpers.MockClient(req =>
            new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    """{"state":"FAILED","statusCode":400,"message":"Alarm already acknowledged!"}""",
                    System.Text.Encoding.UTF8, "application/json")
            });
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        var r = await api.AcknowledgeAsync("dup-ack");

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("Alarm already acknowledged!");
        await Assert.That(r.StatusCode).IsEqualTo(400);
    }

    [Test]
    [Arguments(null, "{}")]
    [Arguments("Jon", """{"message":"Jon"}""")]
    public async Task RaiseMob_SendsTheMessage_WhenThereIsOne(string? message, string body)
    {
        string? sent = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            sent = req.Content!.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"m1"}""") };
        });
        var api = new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);

        var raised = await api.RaiseMobAsync(message);

        await Assert.That((raised.Value, sent)).IsEqualTo(("m1", body));
    }
}
