using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

public class AutopilotApiTests
{
    [Test]
    public async Task AutopilotApi_AdjustHeading_Puts_The_Angle_In_Radians()
    {
        var (api, sent) = Autopilot(HttpStatusCode.OK);

        var result = await api.AdjustHeadingAsync(10);

        await Assert.That(result.Success).IsTrue();
        var (method, path, body) = sent.Single();
        await Assert.That((method, path)).IsEqualTo((HttpMethod.Put, "/signalk/v2/api/vessels/self/autopilots/_default/target/adjust"));
        await Assert.That(body!["value"]!.GetValue<double>()).IsEqualTo(0.17453).Within(0.00001);
        await Assert.That(body["units"]!.GetValue<string>()).IsEqualTo("rad");
    }

    [Test]
    public async Task AutopilotApi_SetState_Puts_The_State()
    {
        var (api, sent) = Autopilot(HttpStatusCode.OK);

        var result = await api.SetStateAsync("auto");

        await Assert.That(result.Success).IsTrue();
        var (method, path, body) = sent.Single();
        await Assert.That((method, path)).IsEqualTo((HttpMethod.Put, "/signalk/v2/api/vessels/self/autopilots/_default/state"));
        await Assert.That(body!.ToJsonString()).IsEqualTo("""{"value":"auto"}""");
    }

    // A server without the Autopilot API.
    [Test]
    public async Task AutopilotApi_The_Commands_Fail_When_The_Server_Does_Not_Know_Them()
    {
        var (api, _) = Autopilot(HttpStatusCode.NotFound);

        await Assert.That((await api.SetStateAsync("auto")).StatusCode).IsEqualTo(404);
        await Assert.That((await api.AdjustHeadingAsync(10)).Success).IsFalse();
    }

    // Only an answer that lists no pilot says that there is none.
    [Test]
    [Arguments(HttpStatusCode.OK, "{}", true)]
    [Arguments(HttpStatusCode.OK, """{"pypilot":{"provider":"pypilot-plugin","isDefault":true}}""", false)]
    [Arguments(HttpStatusCode.OK, "null", false)]
    [Arguments(HttpStatusCode.OK, "<html>", false)]
    [Arguments(HttpStatusCode.NotFound, "{}", false)]
    public async Task AutopilotApi_Asks_The_Server_Whether_It_Has_A_Pilot(HttpStatusCode status, string body, bool none)
    {
        var asked = new List<(HttpMethod, string)>();
        var http = ApiTestHelpers.MockClient(req =>
        {
            asked.Add((req.Method, req.RequestUri!.AbsolutePath));
            return new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        });

        var result = await Api(http).HasNoProviderAsync();

        await Assert.That(result).IsEqualTo(none);
        await Assert.That(asked).IsEquivalentTo([(HttpMethod.Get, "/signalk/v2/api/vessels/self/autopilots")]);
    }

    private static AutopilotApi Api(HttpClient http) =>
        new(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<AutopilotApi>.Instance);

    private static (AutopilotApi Api, List<(HttpMethod Method, string Path, JsonNode? Body)> Sent) Autopilot(HttpStatusCode answer)
    {
        var sent = new List<(HttpMethod, string, JsonNode?)>();
        var http = ApiTestHelpers.MockClient(req =>
        {
            sent.Add((req.Method, req.RequestUri!.AbsolutePath, JsonNode.Parse(req.Content!.ReadAsStringAsync().Result)));
            return new HttpResponseMessage(answer);
        });
        return (Api(http), sent);
    }
}
