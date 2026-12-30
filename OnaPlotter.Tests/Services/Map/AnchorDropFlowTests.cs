using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>Pins that one drop runs at a time, and how long one the server
/// accepted may stay unseen on the stream before the helm is told that
/// nothing watches the boat.</summary>
public class AnchorDropFlowTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly FakeSignalkClient _client = new();
    private readonly DropApi _api = new();
    private readonly ToastService _toasts;
    private readonly AnchorDropFlow _flow;
    private int _changes;

    public AnchorDropFlowTests()
    {
        _toasts = new ToastService(_time);
        _client.Connect();
        _flow = new AnchorDropFlow(_api, _client, _toasts, _time);
        _flow.Changed += () => _changes++;
    }

    [After(Test)]
    public void Dispose() => _flow.Dispose();

    private sealed class DropApi : IAnchorAlarmApi
    {
        public TaskCompletionSource<ApiResult>? Held { get; set; }
        public TaskCompletionSource<ApiResult>? HeldRaise { get; set; }
        public List<string> Calls { get; } = [];
        public int Drops => Calls.Count(c => c == "drop");

        public Task<ApiResult> DropAsync(CancellationToken ct = default)
        {
            Calls.Add("drop");
            return Held?.Task ?? Task.FromResult(new ApiResult(true));
        }

        public Task<ApiResult> SetMaxRadiusAsync(double radiusMeters, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> RaiseAsync(CancellationToken ct = default)
        {
            Calls.Add("raise");
            return HeldRaise?.Task ?? Task.FromResult(ApiResult.Ok);
        }
        public Task<ApiResult> SetPositionAsync(double latitude, double longitude, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private IEnumerable<string> Notices => _toasts.Active.Select(t => t.Message);

    private void Wait(int seconds)
    {
        for (int i = 0; i < seconds; i++) _time.Advance(TimeSpan.FromSeconds(1));
    }

    private void NewLink()
    {
        _client.Disconnect();
        _client.Connect();
    }

    private void Seen()
    {
        _client.Data.ApplyAnchorPosition(47.4, 8.5);
        _client.RaiseDataChanged();
    }

    private void Raised()
    {
        _client.Data.ClearAnchor();
        _client.RaiseDataChanged();
    }

    [Test]
    public async Task PendingUntilThePositionArrives_AndARaiseAfterItIsARaise()
    {
        await _flow.DropAsync();
        Wait(5);
        await Assert.That(_flow.Pending).IsTrue();

        Seen();
        await Assert.That(_flow.Pending).IsFalse();
        Raised();
        await Assert.That(_flow.Pending).IsFalse();
        Wait(60);
        await Assert.That(Notices).IsEmpty();
    }

    [Test]
    public async Task PositionAheadOfTheReply_NothingPending()
    {
        _api.Held = new();
        var drop = _flow.DropAsync();
        Seen();
        _api.Held.SetResult(new(true));
        await drop;
        Raised();
        await Assert.That(_flow.InProgress).IsFalse();
    }

    [Test]
    public async Task OneDropAtATime_UntilItsPositionIsHere()
    {
        _api.Held = new();
        var first = _flow.DropAsync();
        await Assert.That(await _flow.DropAsync()).IsNull();
        _api.Held.SetResult(new(true));
        await Assert.That((await first)!.Value.Outcome).IsEqualTo(AnchorDropOutcome.Down);
        await Assert.That(await _flow.DropAsync()).IsNull();
        await Assert.That(_api.Drops).IsEqualTo(1);
    }

    [Test]
    public async Task ARefusedDrop_IsReturned_AndCanBeTriedAgain()
    {
        _api.Held = new();
        var drop = _flow.DropAsync();
        _api.Held.SetResult(new(false, StatusCode: 403));
        await Assert.That((await drop)!.Value.Outcome).IsEqualTo(AnchorDropOutcome.NotDropped);
        await Assert.That((_flow.InProgress, _changes)).IsEqualTo((false, 2));

        _api.Held = null;
        await Assert.That((await _flow.DropAsync())!.Value.Outcome).IsEqualTo(AnchorDropOutcome.Down);
    }

    [Test]
    [Arguments(null)]
    [Arguments(504)]
    public async Task ADropWithoutAnAnswer_IsWaitedFor(int? proxyStatus)
    {
        // The server may have it: a second drop would move the anchor.
        _api.Held = new();
        var drop = _flow.DropAsync();
        if (proxyStatus is { } status) _api.Held.SetResult(new(false, StatusCode: status));
        else _api.Held.SetException(new HttpRequestException("link lost"));
        await Assert.That((await drop)!.Value.Outcome).IsEqualTo(AnchorDropOutcome.Unconfirmed);
        await Assert.That(_flow.Pending).IsTrue();

        Wait(10);
        await Assert.That(Notices).IsEquivalentTo([AnchorDropFlow.NotConfirmed]);
        Seen();
        await Assert.That(Notices).IsEmpty();
    }

    [Test]
    public async Task OwnRadius_LastsFromBeforeThePositionUntilTheAnchorIsGone()
    {
        await _flow.DropAsync();
        _flow.OwnRadius = 40;
        _client.RaiseDataChanged();
        Seen();
        await Assert.That(_flow.OwnRadius).IsEqualTo(40);

        Raised();
        await Assert.That(_flow.OwnRadius).IsNull();
    }

    [Test]
    public async Task OwnRadius_SetBeforeTheAnswer_Stays()
    {
        _api.Held = new();
        var drop = _flow.DropAsync();
        Seen();
        _flow.OwnRadius = 40;
        _api.Held.SetResult(new(true));
        await drop;
        await Assert.That(_flow.OwnRadius).IsEqualTo(40);
    }

    [Test]
    [Arguments(null, null, null, AnchorDropOutcome.Unconfirmed)]
    [Arguments(null, true, null, AnchorDropOutcome.Down)]
    [Arguments(null, true, 40.0, AnchorDropOutcome.Down)]
    [Arguments(null, true, 60.0, AnchorDropOutcome.Unconfirmed)]
    [Arguments(403, true, null, AnchorDropOutcome.NotDropped)]
    public async Task AFailedDrop_IsDown_WhenNoAnswerCameAndTheAnchorIsItsOwn(
        int? status, bool? isSeen, double? radius, AnchorDropOutcome outcome)
    {
        _api.Held = new();
        var drop = _flow.DropAsync();
        if (isSeen == true) Seen();
        _flow.OwnRadius = 40;
        if (radius is { } r) _client.Data.Apply("navigation.anchor.maxRadius", r);
        _api.Held.SetResult(new(false, StatusCode: status));

        await Assert.That((await drop)!.Value.Outcome).IsEqualTo(outcome);
    }

    [Test]
    public async Task ARadiusOnTheServer_IsClearedBeforeTheDrop_HereToo()
    {
        _client.Data.Apply("navigation.anchor.maxRadius", 40);

        await _flow.DropAsync();
        Seen();

        await Assert.That(string.Join(",", _api.Calls)).IsEqualTo("raise,drop");
        await Assert.That(_client.Data.AnchorIncomplete).IsTrue();
    }

    [Test]
    [Arguments(null)]
    [Arguments(403)]
    public async Task WhenTheRaiseFails_NoDropIsSent_AndNoneIsWaitedFor(int? status)
    {
        await _flow.DropAsync();
        Wait(10);
        _api.HeldRaise = new();

        var second = _flow.DropAsync();
        // The pin of the first one, late, is not the second one's.
        Seen();
        _api.HeldRaise.SetResult(ApiResult.Fail("down", status));
        var drop = await second;

        await Assert.That(drop!.Value.Outcome).IsEqualTo(AnchorDropOutcome.NotDropped);
        await Assert.That(drop.Value.Result.Error!).Contains("could not be cleared first (down)");
        await Assert.That(drop.Value.Result.StatusCode).IsEqualTo(status);
        await Assert.That(Notices).IsEmpty();
        await Assert.That((_api.Drops, _flow.InProgress)).IsEqualTo((1, false));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task WithoutADrop_ANoticeSaysThatNothingWatches_UntilAnAnchorIsThere(bool isRaised)
    {
        // The raise may have ended the watch of an anchor not heard of here,
        // also when its answer was lost.
        var refused = new TaskCompletionSource<ApiResult>();
        refused.SetResult(isRaised ? ApiResult.Fail("no position", 403) : ApiResult.Fail("link lost"));
        if (isRaised) _api.Held = refused;
        else _api.HeldRaise = refused;

        await _flow.DropAsync();
        await Assert.That(Notices).IsEquivalentTo([AnchorDropFlow.NotDropped]);

        Seen();
        await Assert.That(Notices).IsEmpty();
    }

    [Test]
    public async Task NeverSeen_GivesUp_WithANoticeThatStays()
    {
        await _flow.DropAsync();
        Wait(9);
        await Assert.That(Notices).IsEmpty();
        int before = _changes;
        Wait(60);
        await Assert.That(Notices).IsEquivalentTo([AnchorDropFlow.NotConfirmed]);
        await Assert.That((_flow.InProgress, _changes)).IsEqualTo((false, before + 1));
    }

    [Test]
    public async Task TheNotice_GoesWhenAnAnchorShowsUp()
    {
        await _flow.DropAsync();
        Wait(10);
        Seen();
        await Assert.That(Notices).IsEmpty();
    }

    [Test]
    public async Task ANewDrop_TakesTheNoticeAway_AndHasTheWholeWait()
    {
        await _flow.DropAsync();
        Wait(10);
        await _flow.DropAsync();
        await Assert.That(Notices).IsEmpty();
        Wait(9);
        await Assert.That(_flow.Pending).IsTrue();
        Wait(1);
        await Assert.That(Notices).IsEquivalentTo([AnchorDropFlow.NotConfirmed]);
    }

    [Test]
    public async Task ANewLink_HasTheWholeWait()
    {
        await _flow.DropAsync();
        Wait(9);
        _client.Disconnect();
        Wait(60);
        await Assert.That(Notices).IsEquivalentTo([AnchorDropFlow.NoLink]);
        _client.Connect();
        await Assert.That(Notices).IsEmpty();
        Wait(9);
        await Assert.That(_flow.Pending).IsTrue();
        Wait(1);
        await Assert.That(_flow.Pending).IsFalse();
    }

    [Test]
    public async Task ARaiseThatFailsWithoutAReason_SaysThatItHasNone()
    {
        _api.HeldRaise = new();
        _api.HeldRaise.SetResult(ApiResult.Fail());

        var drop = await _flow.DropAsync();

        await Assert.That(drop!.Value.Result.Error!).Contains("could not be cleared first (no reason given)");
    }

    // The chart page, which listens, can be left while the position is due.
    [Test]
    public async Task WithNobodyListening_ALostDropIsStillReported()
    {
        using var flow = new AnchorDropFlow(_api, _client, _toasts, _time);

        await flow.DropAsync();
        Wait(10);

        await Assert.That(Notices).IsEquivalentTo([AnchorDropFlow.NotConfirmed]);
    }

    // The client applies what it hears before it tells anyone.
    [Test]
    public async Task APositionAppliedButNotYetAnnounced_EndsTheWaitWithoutANotice()
    {
        await _flow.DropAsync();
        Wait(9);
        _client.Data.ApplyAnchorPosition(47.4, 8.5);
        int before = _changes;

        Wait(5);

        await Assert.That(Notices).IsEmpty();
        await Assert.That(_changes).IsEqualTo(before + 1);
    }

    [Test]
    public async Task ALinkThatKeepsBreaking_DoesNotPutTheReportOffForGood()
    {
        await _flow.DropAsync();
        for (int i = 0; i < 5; i++)
        {
            Wait(5);
            NewLink();
        }
        await Assert.That(_flow.Pending).IsTrue();
        Wait(5);
        await Assert.That(Notices).IsEquivalentTo([AnchorDropFlow.NotConfirmed]);
    }
}
