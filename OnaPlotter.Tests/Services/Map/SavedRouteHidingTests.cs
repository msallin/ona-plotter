using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Map;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Services.Map;

public class SavedRouteHidingTests
{
    private readonly ChartCallRecorder _chart = new();
    private readonly FakeTimeProvider _time = new(TestClock.FixedUtcNow);
    private readonly List<string> _restored = [];
    private readonly HashSet<string> _failing = [];
    private readonly HashSet<string> _enabled = ["r1", "r2"];
    private readonly SavedRouteHiding _hiding;

    public SavedRouteHidingTests() => _hiding = new(
        new FakeMapLayers(_chart.Around(MapLayers.Silent)),
        id =>
        {
            _restored.Add(id);
            if (_failing.Contains(id)) throw new InvalidOperationException("the chart failed");
        },
        _time, NullLogger.Instance);

    [Test]
    [Arguments("r1", 1)]
    [Arguments("r3", 0)]  // switched off: no line to take off
    public async Task The_Active_Route_Is_Hidden_Until_Another_Is_Active(string id, int removals)
    {
        _hiding.Hide(id, _enabled);
        _hiding.Release(id);
        await Assert.That((_hiding.HiddenId, _chart.Count("RemoveRoute"))).IsEqualTo((id, removals));

        _hiding.Release(null);

        await Assert.That(_hiding.HiddenId).IsNull();
    }

    [Test]
    public async Task Only_A_Line_Switched_On_And_Not_Active_Again_Comes_Back()
    {
        foreach (var id in new[] { "r1", "r2", "r3" })
        {
            _hiding.Hide(id, _enabled);
            _hiding.Release(null);
        }

        _hiding.RestoreDue("r2", _enabled);
        _hiding.RestoreDue(null, _enabled);

        await Assert.That(_restored).IsEquivalentTo(["r1"]);
    }

    [Test]
    public async Task A_Line_That_Fails_Holds_Up_No_Other_And_Is_Tried_Again_Later()
    {
        _failing.Add("r1");
        foreach (var id in new[] { "r1", "r2" })
        {
            _hiding.Hide(id, _enabled);
            _hiding.Release(null);
        }

        _hiding.RestoreDue(null, _enabled);
        _failing.Clear();
        _time.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromTicks(1));
        _hiding.RestoreDue(null, _enabled);
        await Assert.That(_restored).IsEquivalentTo(["r1", "r2"], CollectionOrdering.Matching);

        _time.Advance(TimeSpan.FromTicks(1));
        _hiding.RestoreDue(null, _enabled);
        _hiding.RestoreDue(null, _enabled);
        await Assert.That(_restored).IsEquivalentTo(["r1", "r2", "r1"], CollectionOrdering.Matching);
    }
}
