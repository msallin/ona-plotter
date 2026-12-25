using OnaPlotter.Services.Map;
using TUnit.Assertions.Enums;
using TUnit.Core.Executors;

namespace OnaPlotter.Tests.Services.Map;

public class ResourceMirrorTests
{
    private sealed record Item(string Id, string Name);

    private readonly Dictionary<string, Item> _store = [];
    private readonly List<string> _chart = [];
    private readonly List<string> _reports = [];
    private readonly List<string> _gone = [];
    private int _batches;
    private readonly TaskCompletionSource _start = new();
    private readonly ResourceMirror<Item> _mirror;
    /// <summary>Ids the chart neither draws nor drops.</summary>
    private readonly HashSet<string> _refused = [];

    public ResourceMirrorTests() => _mirror = new("buoy", i => i.Id, _store.GetValueOrDefault,
        redraw: i => OnChart(i.Id, $"draw {i.Id} {i.Name}"),
        drop: id => OnChart(id, $"drop {id}"),
        applied: gone =>
        {
            _batches++;
            _gone.AddRange(gone);
            return Task.CompletedTask;
        },
        report: (_, action) => _reports.Add(action),
        startAfter: _start.Task);

    /// <summary>What happens while the chart is still at a call.</summary>
    private readonly Dictionary<string, Func<Task>> _then = [];

    private Task OnChart(string id, string what)
    {
        if (_refused.Contains(id)) return Task.FromException(new InvalidOperationException("refused"));
        _chart.Add(what);
        return _then.GetValueOrDefault(what)?.Invoke() ?? Task.CompletedTask;
    }

    private void Store(params Item[] items)
    {
        foreach (var item in items) _store[item.Id] = item;
    }

    private void Load(params Item[] items)
    {
        Store(items);
        _mirror.Load(_store.Values);
    }

    private string Names => string.Join(",", _mirror.Items.Select(i => i.Name));

    [Test]
    public async Task Changes_Replace_And_Append_What_The_Store_Has_By_Now()
    {
        Load(new("a", "A"), new("b", "B"));
        Store(new("b", "B2"), new("c", "C"));

        await _mirror.ApplyChangedAsync(["b", "gone", "c"]);

        await Assert.That(Names).IsEqualTo("A,B2,C");
        await Assert.That(_mirror.Find("b")).IsEqualTo(new Item("b", "B2"));
        await Assert.That(_chart).IsEquivalentTo(["draw b B2", "draw c C"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Removals_Leave_The_List_And_The_Chart()
    {
        Load(new("a", "A"), new("b", "B"), new("c", "C"));
        _store.Remove("a");
        _store.Remove("c");

        await _mirror.ApplyRemovedAsync(["a", "c"]);

        await Assert.That(Names).IsEqualTo("B");
        await Assert.That(_chart).IsEquivalentTo(["drop a", "drop c"], CollectionOrdering.Matching);
        await Assert.That(_gone).IsEquivalentTo(["a", "c"]);
    }

    [Test]
    public async Task A_Removed_Id_That_Is_There_Again_Stays()
    {
        Load(new Item("a", "A"));
        Store(new Item("a", "A2"));
        await _mirror.ApplyChangedAsync(["a"]);

        await _mirror.ApplyRemovedAsync(["a"]);

        await Assert.That(Names).IsEqualTo("A2");
        await Assert.That(_chart).IsEquivalentTo(["draw a A2"], CollectionOrdering.Matching);
        await Assert.That((_batches, _gone.Count)).IsEqualTo((1, 0));
    }

    [Test]
    public async Task An_Id_Created_Again_While_Its_Removal_Batch_Runs_Stays()
    {
        Load(new("a", "A"), new("b", "B"));
        _store.Clear();
        _then["drop a"] = () =>
        {
            Store(new Item("b", "B2"));
            return _mirror.ApplyChangedAsync(["b"]);
        };

        await _mirror.ApplyRemovedAsync(["a", "b"]);

        await Assert.That(Names).IsEqualTo("B2");
        await Assert.That(_chart).IsEquivalentTo(["drop a", "draw b B2"], CollectionOrdering.Matching);
        await Assert.That(_gone).IsEquivalentTo(["a"]);
    }

    [Test]
    public async Task An_Id_Deleted_While_It_Is_Redrawn_Is_Off_The_Chart_After_It()
    {
        Load(new("a", "A"), new("b", "B"));
        Store(new("a", "A2"), new("b", "B2"));
        var drawing = new TaskCompletionSource();
        _then["draw a A2"] = () => drawing.Task;

        var changes = _mirror.ApplyChangedAsync(["a", "b"]);
        _store.Remove("a");
        await _mirror.ApplyRemovedAsync(["a"]);
        drawing.SetResult();
        await changes;

        await Assert.That(Names).IsEqualTo("B2");
        await Assert.That(_chart).IsEquivalentTo(["draw a A2", "drop a", "drop a", "draw b B2"],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Failing_Id_Is_Reported_And_The_Rest_Of_Its_Batch_Applied()
    {
        Load(new("a", "A"), new("b", "B"));
        _refused.Add("a");

        await _mirror.ApplyChangedAsync(["a", "b"]);
        _store.Clear();
        await _mirror.ApplyRemovedAsync(["a", "b"]);

        await Assert.That(_chart).IsEquivalentTo(["draw b B", "drop b"], CollectionOrdering.Matching);
        await Assert.That(_reports).IsEquivalentTo(["Apply buoy change a", "Drop buoy a"], CollectionOrdering.Matching);
        await Assert.That(_mirror.Items).IsEmpty();
    }

    [Test, TestExecutor<SingleThreadedExecutor>]
    public async Task A_Burst_Waits_For_The_Start_And_Is_One_Batch()
    {
        Load(new Item("a", "A"));
        Store(new("a", "A2"), new("b", "B"));

        _mirror.Changed("a");
        _mirror.Changed("b");
        _mirror.Changed("a");
        var applied = _mirror.WhenChangedAsync();
        await Task.Yield();
        await Task.Yield();
        await Assert.That(_chart).IsEmpty();

        _start.SetResult();
        await applied;
        await Assert.That(Names).IsEqualTo("A2,B");
        await Assert.That((_batches, _chart.Count)).IsEqualTo((1, 2));
    }

    [Test, TestExecutor<SingleThreadedExecutor>]
    public async Task A_Removal_From_The_Store_Is_Applied()
    {
        Load(new("a", "A"), new("b", "B"));
        _start.SetResult();
        _store.Remove("a");
        var dropped = new TaskCompletionSource();
        _then["drop a"] = () => { dropped.SetResult(); return Task.CompletedTask; };

        _mirror.Removed("a");
        await dropped.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(Names).IsEqualTo("B");
    }

    [Test, TestExecutor<SingleThreadedExecutor>]
    public async Task A_Stopped_One_Leaves_The_Chart_Alone()
    {
        Load(new Item("a", "A"));
        _mirror.Changed("a");
        _mirror.Stop();
        _start.SetResult();
        await _mirror.WhenChangedAsync();
        _store.Clear();
        await _mirror.ApplyRemovedAsync(["a"]);

        await Assert.That((_batches, _chart.Count, Names)).IsEqualTo((0, 0, "A"));
    }
}
