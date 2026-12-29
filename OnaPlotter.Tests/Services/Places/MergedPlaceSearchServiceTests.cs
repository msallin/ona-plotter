using OnaPlotter.Services.Places;

namespace OnaPlotter.Tests.Services.Places;

public class MergedPlaceSearchServiceTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    private sealed class StubProvider(params PlaceResult[] hits) : IPlaceSearchService
    {
        public TaskCompletionSource? Gate { get; init; }
        public Exception? Fail { get; init; }
        public int CallCount { get; private set; }
        public async Task<IReadOnlyList<PlaceResult>> SearchAsync(string query, CancellationToken ct = default)
        {
            CallCount++;
            if (Gate is not null) await Gate.Task;
            if (Fail is not null) throw Fail;
            return hits;
        }
    }

    private static PlaceResult Own(string name) => new(name, name, 52.5, 13.4, PlaceSource.Waypoint);

    private static PlaceResult Online(string name) => new(name, name, 0, 0, PlaceSource.Photon);

    private static async Task<List<string>> StepsAsync(MergedPlaceSearchService service)
    {
        List<string> steps = [];
        await foreach (var found in service.SearchStepsAsync("ber"))
            steps.Add(string.Join(",", found.Select(r => r.Name)));
        return steps;
    }

    [Test]
    public async Task A_Blank_Query_Asks_Nobody()
    {
        var own = new StubProvider(Own("Wpt"));
        var online = new StubProvider(Online("X"));

        await using var steps = new MergedPlaceSearchService(own, online).SearchStepsAsync("   ").GetAsyncEnumerator();

        await Assert.That(await steps.MoveNextAsync()).IsFalse();
        await Assert.That(own.CallCount + online.CallCount).IsEqualTo(0);
    }

    [Test]
    public async Task Own_Places_Come_While_The_Online_Search_Is_Out_And_Stay_First()
    {
        var online = new StubProvider(Online("Berlin city"), Online("Bern")) { Gate = new TaskCompletionSource() };
        var service = new MergedPlaceSearchService(new StubProvider(Own("Berlin Anchorage")), online);
        await using var steps = service.SearchStepsAsync("ber").GetAsyncEnumerator();

        await Assert.That(await steps.MoveNextAsync().AsTask().WaitAsync(Bound)).IsTrue();
        await Assert.That(steps.Current.Select(r => r.Name)).IsEquivalentTo(["Berlin Anchorage"]);
        await Assert.That(online.CallCount).IsEqualTo(1);

        online.Gate.SetResult();
        await Assert.That(await steps.MoveNextAsync().AsTask().WaitAsync(Bound)).IsTrue();
        await Assert.That(string.Join(",", steps.Current.Select(r => r.Name)))
            .IsEqualTo("Berlin Anchorage,Berlin city,Bern");
        await Assert.That(await steps.MoveNextAsync()).IsFalse();
    }

    [Test]
    public async Task Without_Own_Places_There_Is_One_Step()
    {
        var service = new MergedPlaceSearchService(new StubProvider(), new StubProvider(Online("Bern")));

        await Assert.That(await StepsAsync(service)).IsEquivalentTo(["Bern"]);
    }

    [Test]
    public async Task A_Fault_Online_Comes_After_The_Own_Places()
    {
        var fault = new InvalidOperationException("broken");
        var service = new MergedPlaceSearchService(
            new StubProvider(Own("Berlin")), new StubProvider { Fail = fault });
        await using var steps = service.SearchStepsAsync("ber").GetAsyncEnumerator();

        await Assert.That(await steps.MoveNextAsync()).IsTrue();
        await Assert.That(steps.Current.Single().Name).IsEqualTo("Berlin");
        var thrown = await Assert.That(async () => await steps.MoveNextAsync())
            .Throws<InvalidOperationException>();
        await Assert.That(thrown).IsSameReferenceAs(fault);
    }
}
