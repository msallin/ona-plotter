using System.Net;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary><see cref="VectorBaseMap"/>: always listed, and nothing is asked
/// of the internet unless the map is switched on.</summary>
public class VectorBaseMapTests
{
    private const string Build1 = "https://tiles.example/planet/1/{z}/{x}/{y}.pbf";
    private const string Build2 = "https://tiles.example/planet/2/{z}/{x}/{y}.pbf";

    [Test]
    public async Task Not_Switched_On_It_Asks_For_Nothing()
    {
        int requests = 0;
        var settings = new FakeSettings { VectorBaseTileUrl = Build1, EnabledChartIds = new HashSet<string> { "osm", "openseamap" } };
        var map = ApiTestHelpers.VectorBase(settings, Answering(() => requests++));

        map.SetWanted(false);

        await Assert.That(map.Chart.GetTileUrl()).IsEqualTo(Build1);
        await Assert.That(requests).IsEqualTo(0);
    }

    [Test]
    public async Task Saved_As_Switched_On_It_Has_The_Saved_Address_Until_The_New_One_Comes()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        var settings = new FakeSettings { VectorBaseTileUrl = Build1, EnabledChartIds = new HashSet<string> { "osm", "osm-vector" } };
        var map = ApiTestHelpers.VectorBase(settings, new HttpClient(new Gated(gate.Task)));
        var changed = new TaskCompletionSource();
        map.Changed += () => changed.TrySetResult();
        await Assert.That(map.Chart.GetTileUrl()).IsEqualTo(Build1);

        gate.SetResult(TileJson());
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(map.Chart.GetTileUrl()).IsEqualTo(Build2);
        await Eventually.Is(() => settings.VectorBaseTileUrl == Build2);
    }

    [Test]
    public async Task Switched_On_It_Asks_Once_And_Keeps_The_Address_When_Off_Again()
    {
        int requests = 0, changes = 0;
        var map = ApiTestHelpers.VectorBase(new FakeSettings(), Answering(() => requests++));
        map.Changed += () => changes++;
        await Assert.That(map.Chart.GetTileUrl()).IsNull();

        map.SetWanted(true);
        map.SetWanted(true);
        await Eventually.Is(() => map.Chart.GetTileUrl() == Build2);
        map.SetWanted(false);

        await Assert.That(map.Chart.GetTileUrl()).IsEqualTo(Build2);
        await Assert.That(requests).IsEqualTo(1);
        await Assert.That(changes).IsEqualTo(1);
    }

    [Test]
    public async Task Switched_Off_Before_The_Answer_It_Drops_It()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        var settings = new FakeSettings();
        var map = ApiTestHelpers.VectorBase(settings, new HttpClient(new Gated(gate.Task)));

        map.SetWanted(true);
        map.SetWanted(false);
        gate.SetResult(TileJson());

        await Assert.That(map.Chart.GetTileUrl()).IsNull();
        await Assert.That(settings.VectorBaseTileUrl).IsEqualTo("");
    }

    [Test]
    public async Task An_App_That_Stops_Drops_The_Answer_Still_On_Its_Way()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        var settings = new FakeSettings { EnabledChartIds = new HashSet<string> { "osm-vector" } };
        var map = ApiTestHelpers.VectorBase(settings, new HttpClient(new Gated(gate.Task)));
        await map.StartAsync(CancellationToken.None);

        await map.StopAsync(CancellationToken.None);
        gate.SetResult(TileJson());

        await Assert.That(map.Chart.GetTileUrl()).IsNull();
        await Assert.That(settings.VectorBaseTileUrl).IsEqualTo("");
    }

    [Test]
    public async Task A_Page_That_Holds_It_Has_Its_Address_Whatever_The_Chart_Chose()
    {
        int requests = 0;
        var map = ApiTestHelpers.VectorBase(new FakeSettings(), Answering(() => requests++));

        var page = map.Hold();
        await Eventually.Is(() => map.Chart.GetTileUrl() == Build2);
        // Switched off on the chart, it is still the page's.
        map.SetWanted(false);
        map.Hold().Dispose();
        await Assert.That(requests).IsEqualTo(1);

        page.Dispose();
        page.Dispose();
        // Nobody left: the next one starts over.
        using var again = map.Hold();
        await Eventually.Is(() => requests == 2);
    }

    [Test]
    public async Task A_Page_That_Leaves_Keeps_The_Chart_S_Choice()
    {
        int requests = 0;
        var map = ApiTestHelpers.VectorBase(new FakeSettings(), Answering(() => requests++));
        map.SetWanted(true);
        await Eventually.Is(() => requests == 1);

        map.Hold().Dispose();
        map.SetWanted(true);

        // Never stopped, so never started again.
        await Assert.That(requests).IsEqualTo(1);
    }

    private static HttpClient Answering(Action onRequest) => ApiTestHelpers.MockClient(_ =>
    {
        onRequest();
        return TileJson();
    });

    private static HttpResponseMessage TileJson() =>
        new(HttpStatusCode.OK) { Content = new StringContent($$"""{"tiles":["{{Build2}}"]}""") };

    private sealed class Gated(Task<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            answer.WaitAsync(ct);
    }
}
