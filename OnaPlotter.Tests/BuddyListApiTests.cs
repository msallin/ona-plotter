using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

public class BuddyListApiTests
{
    private static BuddyListApi NewApi(HttpClient client) =>
        new(client, ApiTestHelpers.FixedBaseUrl(), NullLogger<BuddyListApi>.Instance);

    [Test]
    [Arguments(HttpStatusCode.NotFound)] // without the plugin
    [Arguments(HttpStatusCode.ServiceUnavailable)]
    public async Task GetAllAsync_RefusedRequest_ReturnsNull(HttpStatusCode status)
    {
        var api = NewApi(ApiTestHelpers.MockClient(_ => new HttpResponseMessage(status)));

        await Assert.That(await api.GetAllAsync()).IsNull();
    }

    [Test]
    public async Task GetAllAsync_200_ParsesEntries()
    {
        const string body = """
        {
          "urn:mrn:imo:mmsi:338246284": { "name": "Morning Star" },
          "urn:mrn:imo:mmsi:123456789": { "name": "Sea Swallow" }
        }
        """;
        var client = ApiTestHelpers.JsonClient(_ => body);
        var api = NewApi(client);

        var result = await api.GetAllAsync();

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Count).IsEqualTo(2);

        var morning = result.First(b => b.Name == "Morning Star");
        await Assert.That(morning.Mmsi).IsEqualTo("338246284");
    }

    [Test]
    public async Task GetAllAsync_MissingName_FallsBackToUrn()
    {
        // The plugin's docs say each entry has a `name`, but we shouldn't
        // assume that - defend against malformed entries so a single bad
        // buddy doesn't break the whole list.
        const string body = """
        {
          "urn:mrn:imo:mmsi:000000001": {}
        }
        """;
        var client = ApiTestHelpers.JsonClient(_ => body);
        var api = NewApi(client);

        var result = await api.GetAllAsync();

        await Assert.That(result).IsNotNull();
        await Assert.That(result![0].Name).IsEqualTo("urn:mrn:imo:mmsi:000000001");
    }

    [Test]
    public async Task GetAllAsync_NetworkError_ReturnsNull()
    {
        var client = ApiTestHelpers.MockClient(_ => throw new HttpRequestException("DNS fail"));
        var api = NewApi(client);

        var result = await api.GetAllAsync();

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task AddAsync_200_Posts()
    {
        HttpRequestMessage? captured = null;
        string? body = null;
        var client = ApiTestHelpers.MockClient(req =>
        {
            captured = req;
            body = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });
        var api = NewApi(client);

        var r = await api.AddAsync("urn:mrn:imo:mmsi:1234", "Test Boat");

        await Assert.That(r.Success).IsTrue();
        await Assert.That(captured!.Method).IsEqualTo(HttpMethod.Post);
        await Assert.That(captured.RequestUri!.PathAndQuery).IsEqualTo("/signalk/v2/api/resources/buddies");
        await Assert.That(body).IsEqualTo("""{"urn":"urn:mrn:imo:mmsi:1234","name":"Test Boat"}""");
    }

    [Test]
    public async Task RemoveAsync_404_KeepsWhatThePluginSays()
    {
        const string body = """{"state":"FAILED","statusCode":404,"message":"Cannot find buddy with urn: urn:x"}""";
        var client = ApiTestHelpers.MockClient(_ =>
            new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(body) });
        var api = NewApi(client);

        var r = await api.RemoveAsync("urn:x");

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("Cannot find buddy with urn: urn:x");
        await Assert.That(r.StatusCode).IsEqualTo(404);
    }

    [Test]
    public async Task RemoveAsync_HitsCorrectEncodedUrl()
    {
        string? hitPath = null;
        HttpMethod? method = null;
        var client = ApiTestHelpers.MockClient(req =>
        {
            hitPath = req.RequestUri!.AbsoluteUri;
            method = req.Method;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = NewApi(client);

        var r = await api.RemoveAsync("urn:mrn:imo:mmsi:338 246 284");

        await Assert.That(r.Success).IsTrue();
        await Assert.That(method).IsEqualTo(HttpMethod.Delete);
        // The URN embeds spaces (or any char) - must be percent-encoded.
        await Assert.That(hitPath).Contains("338%20246%20284");
    }

    [Test]
    public async Task GetAllAsync_HitsBuddiesPath()
    {
        string? hitPath = null;
        var client = ApiTestHelpers.MockClient(req =>
        {
            hitPath = req.RequestUri!.PathAndQuery;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });
        var api = NewApi(client);

        await api.GetAllAsync();

        await Assert.That(hitPath).IsEqualTo("/signalk/v2/api/resources/buddies");
    }

    [Test]
    public async Task GetAllAsync_BrokenName_FallsBackToUrn_AndKeepsTheOthers()
    {
        var api = NewApi(ApiTestHelpers.JsonClient(_ =>
            """{"urn:mrn:imo:mmsi:1":{"name":"\ud800"},"urn:mrn:imo:mmsi:2":{"name":"Sea Swallow"}}"""));

        var result = await api.GetAllAsync();

        await Assert.That(result!.Select(b => b.Name)).IsEquivalentTo(["urn:mrn:imo:mmsi:1", "Sea Swallow"]);
    }

    [Test]
    public async Task GetAllAsync_NullBody_IsNoBuddies()
    {
        var api = NewApi(ApiTestHelpers.JsonClient(_ => "null"));

        await Assert.That((await api.GetAllAsync())!).IsEmpty();
    }
}
