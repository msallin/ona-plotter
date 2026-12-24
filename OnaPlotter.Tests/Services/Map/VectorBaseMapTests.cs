using System.Net;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary><see cref="VectorBaseMap"/>: the setting decides whether the map
/// is listed and whether anything is asked of the internet.</summary>
public class VectorBaseMapTests
{
    private const string Build1 = "https://tiles.example/planet/1/{z}/{x}/{y}.pbf";
    private const string Build2 = "https://tiles.example/planet/2/{z}/{x}/{y}.pbf";

    [Test]
    public async Task Switched_Off_It_Lists_Nothing_And_Asks_Nothing()
    {
        int requests = 0;
        var settings = new FakeSettings { VectorBaseTileUrl = Build1 };
        using var map = ApiTestHelpers.VectorBase(settings, Answering(() => requests++));

        // Any other setting changes.
        settings.InvokeOnSettingsChanged();

        await Assert.That(map.Chart).IsNull();
        await Assert.That(requests).IsEqualTo(0);
    }

    [Test]
    public async Task Switched_On_It_Has_The_Saved_Address_Until_The_New_One_Comes()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        var settings = new FakeSettings { VectorBasePrototype = true, VectorBaseTileUrl = Build1 };
        using var map = ApiTestHelpers.VectorBase(settings, new HttpClient(new Gated(gate.Task)));
        var changed = new TaskCompletionSource();
        map.Changed += () => changed.TrySetResult();
        await Assert.That(map.Chart!.GetTileUrl()).IsEqualTo(Build1);

        gate.SetResult(TileJson());
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(map.Chart!.GetTileUrl()).IsEqualTo(Build2);
        await Eventually.Is(() => settings.VectorBaseTileUrl == Build2);
    }

    [Test]
    public async Task The_Switch_Is_Followed_While_The_App_Runs()
    {
        int requests = 0, changes = 0;
        var settings = new FakeSettings();
        using var map = ApiTestHelpers.VectorBase(settings, Answering(() => requests++));
        map.Changed += () => changes++;

        await settings.SetVectorBasePrototypeAsync(true);
        await Eventually.Is(() => map.Chart?.GetTileUrl() == Build2);
        // Listed at once, then with its address.
        await Assert.That(changes).IsEqualTo(2);

        await settings.SetVectorBasePrototypeAsync(false);
        await Assert.That(map.Chart).IsNull();
        await Assert.That(changes).IsEqualTo(3);
        await Assert.That(requests).IsEqualTo(1);

        await settings.SetVectorBasePrototypeAsync(true);
        await Assert.That(map.Chart!.GetTileUrl()).IsEqualTo(Build2);
        await Assert.That(requests).IsEqualTo(2);
    }

    [Test]
    public async Task Stopped_It_Follows_The_Switch_No_More()
    {
        int requests = 0;
        var settings = new FakeSettings();
        using var map = ApiTestHelpers.VectorBase(settings, Answering(() => requests++));

        await map.StopAsync(CancellationToken.None);
        await settings.SetVectorBasePrototypeAsync(true);

        await Assert.That(requests).IsEqualTo(0);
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
