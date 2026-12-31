using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>The buddy list from the plugin to the vessels' tags: the helm's
/// own changes, those of another plotter, and answers that fail or come out of
/// order. A boat that is no buddy any more must not stay tagged: the tag keeps
/// it out of the collision alarm.</summary>
public sealed class BuddyFlowTests : IDisposable
{
    private const string Friend = "urn:mrn:imo:mmsi:123456789";
    private static readonly SignalkBuddy Listed = new(Friend, "Friend");

    private readonly FakeTimeProvider _time = new(TestClock.FixedUtcNow);
    private readonly FakeToastService _toasts = new();
    private readonly Plugin _plugin = new();
    private readonly FakeSignalkClient _client = new();
    private readonly AisStore _ais;
    private readonly BuddyFlow _flow;

    public BuddyFlowTests()
    {
        _ais = TestAis.Store(_time);
        _flow = new BuddyFlow(_plugin, _ais, _client, _toasts, _time, NullLogger<BuddyFlow>.Instance);
        _flow.Changed += () => _plugin.Steps.Add($"changed, buddy: {IsBuddy}");
        Tell("navigation.position", """{"latitude":47,"longitude":8}""");
    }

    public void Dispose() => _flow.Dispose();

    private bool IsBuddy => _ais.GetVessels().Single().IsBuddy;

    private void Tell(string path, string json) =>
        _ais.Apply("vessels." + Friend, path, JsonDocument.Parse(json).RootElement);

    private Task ToggleAsync(bool remove, string? name = "Friend", string? mmsi = "123456789") =>
        _flow.ToggleAsync("vessels." + Friend, mmsi, name, isBuddy: remove);

    /// <summary>The flow with <see cref="Friend"/> on its list, and nothing
    /// noted yet.</summary>
    private async Task HaveFriendAsync()
    {
        _plugin.List = [Listed];
        _client.Connect();
        await Assert.That(IsBuddy).IsTrue();
        _plugin.Steps.Clear();
    }

    [Test]
    public async Task A_Buddy_The_Helm_Adds_Counts_Before_The_List_Is_Read_Again()
    {
        _plugin.List = [Listed];

        await ToggleAsync(remove: false);

        await Assert.That(_plugin.Steps).IsEquivalentTo(
            [$"add {Friend} as Friend", "changed, buddy: True", "read", "changed, buddy: True"], CollectionOrdering.Matching);
        await Assert.That(_flow.List).IsEquivalentTo([Listed]);
        await Assert.That(_toasts.Shown).IsEquivalentTo([(ToastLevel.Success, "Added Friend to buddies")]);
    }

    // The list cannot be read again: what the server confirmed stands.
    [Test]
    [Arguments(true, "Removed Friend from buddies")]
    [Arguments(false, "Added Friend to buddies")]
    public async Task A_Change_Stands_Without_The_New_List(bool remove, string told)
    {
        await HaveFriendAsync();
        if (!remove) await ToggleAsync(remove: true);
        _plugin.List = null;

        await ToggleAsync(remove);

        await Assert.That(IsBuddy).IsEqualTo(!remove);
        await Assert.That(_flow.List).IsEquivalentTo(remove ? [] : new[] { Listed });
        await Assert.That(_toasts.Shown[^1]).IsEqualTo((ToastLevel.Success, told));
    }

    [Test]
    [Arguments(" ", "123456789", "MMSI 123456789")]
    [Arguments(null, null, Friend)]
    public async Task A_Vessel_Without_A_Name_Is_Listed_By_Its_Number(string? name, string? mmsi, string label)
    {
        await ToggleAsync(remove: false, name, mmsi);

        await Assert.That(_plugin.Steps[0]).IsEqualTo($"add {Friend} as {label}");
        await Assert.That(_toasts.Shown).IsEquivalentTo([(ToastLevel.Success, $"Added {label} to buddies")]);
    }

    [Test]
    public async Task A_Change_Is_Told_While_No_Page_Listens()
    {
        using var flow = new BuddyFlow(_plugin, _ais, _client, _toasts, _time, NullLogger<BuddyFlow>.Instance);

        await flow.ToggleAsync("vessels." + Friend, mmsi: null, "Friend", isBuddy: false);

        await Assert.That(_toasts.Shown).IsEquivalentTo([(ToastLevel.Success, "Added Friend to buddies")]);
    }

    // Another plotter was first: the plugin refuses with a 404 what is not
    // on its list, and with a 400 what is.
    [Test]
    [Arguments(true, 404, "Removed Friend from buddies")]
    [Arguments(false, 400, "Added Friend to buddies")]
    public async Task A_Buddy_Changed_Elsewhere_Already_Is_Changed_Here_Too(bool remove, int refusal, string told)
    {
        if (remove) await HaveFriendAsync();
        _plugin.List = remove ? [] : [Listed];
        _plugin.Write = ApiResult.Fail("refused", refusal);

        await ToggleAsync(remove);

        await Assert.That(IsBuddy).IsEqualTo(!remove);
        await Assert.That(_plugin.Reads).IsEqualTo(1);
        await Assert.That(_toasts.Shown).IsEquivalentTo([(ToastLevel.Success, told)]);
    }

    [Test]
    [Arguments(true, 401, "refused", "refused")]
    [Arguments(false, 401, "refused", "refused")]
    [Arguments(true, 404, "refused", "refused")]
    [Arguments(false, 404, "refused", "buddy-list plugin not installed")]
    [Arguments(false, 401, null, "buddy-list plugin missing or you're not signed in.")]
    public async Task A_Refused_Change_Keeps_The_List_And_Is_Said_With_The_Reason(
        bool isListRead, int refusal, string? error, string reason)
    {
        await HaveFriendAsync();
        _plugin.List = isListRead ? [Listed] : null;
        _plugin.Write = ApiResult.Fail(error, refusal);

        await ToggleAsync(remove: true);

        await Assert.That(IsBuddy).IsTrue();
        await Assert.That(_flow.List).IsEquivalentTo([Listed]);
        await Assert.That(_toasts.Shown).IsEquivalentTo([(ToastLevel.Error, $"Buddy update failed: {reason}")]);
    }

    [Test]
    public async Task The_Answer_To_A_Read_Before_The_Helms_Change_Does_Not_Undo_It()
    {
        await HaveFriendAsync();
        var held = _plugin.Held = new();
        _client.Connect();
        _plugin.List = null;
        await ToggleAsync(remove: true);

        held.SetResult([Listed]);

        await Assert.That(IsBuddy).IsFalse();
        await Assert.That(_flow.List).IsEmpty();
    }

    [Test]
    public async Task The_List_Is_Read_On_Every_New_Link_And_On_One_That_Is_Up_Already()
    {
        await HaveFriendAsync();

        _client.Disconnect();
        await Assert.That(_plugin.Reads).IsEqualTo(0);
        await Assert.That(IsBuddy).IsTrue();

        // A server started anew has forgotten that it told of the removal.
        _plugin.List = [];
        _client.Connect();
        await Assert.That(IsBuddy).IsFalse();

        using var late = new BuddyFlow(_plugin, _ais, _client, _toasts, _time, NullLogger<BuddyFlow>.Instance);
        await Assert.That(_plugin.Reads).IsEqualTo(2);
    }

    // No hint may come: a server started anew has forgotten the removal.
    [Test]
    public async Task A_New_Link_Asks_Until_The_List_Is_Read_But_Not_More_Than_Hints_Do()
    {
        await HaveFriendAsync();
        _plugin.List = null;

        _client.Connect();
        _time.Advance(BuddyFlow.HintReadInterval);
        await Assert.That(IsBuddy).IsTrue().Because("a list that cannot be read says nothing about the buddies");
        await Assert.That(_plugin.Steps).IsEquivalentTo(["read", "read"]);

        _plugin.List = [];
        _time.Advance(BuddyFlow.HintReadInterval);
        await Assert.That(IsBuddy).IsFalse();

        _time.Advance(2 * BuddyFlow.HintReadInterval);
        await Assert.That(_plugin.Reads).IsEqualTo(3);
    }

    [Test]
    public async Task A_List_Read_On_A_Link_Is_Not_Asked_For_Again()
    {
        await HaveFriendAsync();

        _time.Advance(3 * BuddyFlow.HintReadInterval);

        await Assert.That(_plugin.Reads).IsEqualTo(0);
    }

    [Test]
    public async Task A_Refused_Change_The_Latest_List_Already_Has_Is_Told_As_Done()
    {
        await HaveFriendAsync();
        var held = _plugin.Held = new();
        _plugin.Write = ApiResult.Fail("refused", 404);
        var toggle = ToggleAsync(remove: true);
        // A later read is answered before the one the refusal asked for.
        _plugin.List = [];
        _client.Connect();

        held.SetResult([]);
        await toggle;

        await Assert.That(_toasts.Shown).IsEquivalentTo([(ToastLevel.Success, "Removed Friend from buddies")]);
    }

    [Test]
    public async Task An_Answer_From_Before_A_New_Link_Does_Not_Settle_It()
    {
        await HaveFriendAsync();
        var held = _plugin.Held = new();
        _client.Connect();
        _plugin.List = null;
        _client.Connect();
        held.SetResult([Listed]);
        _plugin.List = [];

        _time.Advance(BuddyFlow.HintInterval);

        await Assert.That(IsBuddy).IsFalse();
    }

    // Without buddies no boat is kept out of the alarm.
    [Test]
    public async Task A_Server_Without_The_Plugin_Is_Asked_Once_Per_Link()
    {
        _plugin.List = null;

        _client.Connect();
        _time.Advance(3 * BuddyFlow.HintReadInterval);

        await Assert.That(_plugin.Reads).IsEqualTo(1);
    }

    [Test]
    public async Task A_Buddy_Removed_On_Another_Plotter_Is_None_Any_More_After_One_Read()
    {
        await HaveFriendAsync();
        _plugin.List = [];

        Tell("buddy", "false");
        await Assert.That(IsBuddy).IsTrue().Because("a vessel could forge the delta; only the list counts");
        _time.Advance(BuddyFlow.HintInterval);
        await Assert.That(IsBuddy).IsFalse();

        _time.Advance(2 * BuddyFlow.HintReadInterval);
        await Assert.That(_plugin.Reads).IsEqualTo(1);
    }

    [Test]
    public async Task A_Hint_Is_Followed_Until_The_List_Is_Read_But_Costs_One_Read_In_Half_A_Minute()
    {
        await HaveFriendAsync();
        _plugin.List = null;

        for (int i = 0; i < 5; i++)
        {
            Tell("buddy", "false");
            _time.Advance(BuddyFlow.HintInterval);
        }
        await Assert.That(_plugin.Reads).IsEqualTo(1);

        _plugin.List = [];
        _time.Advance(BuddyFlow.HintReadInterval);
        await Assert.That(IsBuddy).IsFalse();
    }

    // It came while the list was on its way, which may not have it.
    [Test]
    public async Task A_Hint_During_A_Read_Asks_For_Another()
    {
        await HaveFriendAsync();
        var held = _plugin.Held = new();
        _client.Connect();
        Tell("buddy", "false");
        held.SetResult([Listed]);
        await Assert.That(IsBuddy).IsTrue();
        _plugin.List = [];

        _time.Advance(BuddyFlow.HintInterval);

        await Assert.That(IsBuddy).IsFalse();
    }

    /// <summary>The plugin on the server. A read is answered by
    /// <see cref="List"/>, null when it fails, or later by
    /// <see cref="Held"/>.</summary>
    private sealed class Plugin : IBuddyListApi
    {
        public IReadOnlyList<SignalkBuddy>? List { get; set; } = [];
        public ApiResult Write { get; set; } = ApiResult.Ok;
        public TaskCompletionSource<IReadOnlyList<SignalkBuddy>?>? Held { get; set; }
        public List<string> Steps { get; } = [];
        public int Reads => Steps.Count(s => s == "read");

        public Task<IReadOnlyList<SignalkBuddy>?> GetAllAsync(CancellationToken ct = default)
        {
            Steps.Add("read");
            var held = Held;
            Held = null;
            return held?.Task ?? Task.FromResult(List);
        }

        public Task<ApiResult> AddAsync(string urn, string name, CancellationToken ct = default)
        {
            Steps.Add($"add {urn} as {name}");
            return Task.FromResult(Write);
        }

        public Task<ApiResult> RemoveAsync(string urn, CancellationToken ct = default)
        {
            Steps.Add($"remove {urn}");
            return Task.FromResult(Write);
        }
    }
}
