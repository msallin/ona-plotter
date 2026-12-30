using System.Net;
using System.Text.Json.Nodes;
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

    private static (AutopilotApi Api, List<(HttpMethod Method, string Path, JsonNode? Body)> Sent) Autopilot(HttpStatusCode answer)
    {
        var sent = new List<(HttpMethod, string, JsonNode?)>();
        var http = ApiTestHelpers.MockClient(req =>
        {
            sent.Add((req.Method, req.RequestUri!.AbsolutePath, JsonNode.Parse(req.Content!.ReadAsStringAsync().Result)));
            return new HttpResponseMessage(answer);
        });
        return (new AutopilotApi(http, ApiTestHelpers.FixedBaseUrl()), sent);
    }
}
