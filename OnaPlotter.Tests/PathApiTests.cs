using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

public class PathApiTests
{
    [Test]
    public async Task PathApi_FlattensNavPaths()
    {
        var body = """
        {
            "navigation": {
                "speedOverGround": { "value": 5.0 },
                "position": { "value": {} }
            }
        }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = new PathApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<PathApi>.Instance);

        var paths = await api.GetAvailablePathsAsync();

        await Assert.That(paths).Contains("navigation.position");
        await Assert.That(paths).Contains("navigation.speedOverGround");
    }

    [Test]
    public async Task PathApi_TransportTimeoutOrMalformed_IsEmpty()
    {
        foreach (var http in ApiTestHelpers.FailingClients())
        {
            var api = new PathApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<PathApi>.Instance);
            await Assert.That(await api.GetAvailablePathsAsync()).IsEmpty();
        }
    }
}
