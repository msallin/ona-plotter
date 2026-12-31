using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Tests.Services.Routes;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// The rules of the anchor watch: which panel is open, what is sent to the
/// server and in which order, and what the helm is told, also when an answer is
/// late, lost or a refusal and when the server changes the anchor meanwhile.
/// The words of a notice are in AnchorNoticeTextTests, when a drop counts as
/// down in AnchorDropFlowTests, what only the page does in MapPageAnchorTests.
/// </summary>
[TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
public class AnchorWatchFlowTests
{
    private const double PinLat = 47.0001, MovedLat = 47.0005, OtherLat = 47.0009;

    private static readonly ApiResult Refused = ApiResult.Fail("no", 403);
    private static readonly ApiResult NoAnswer = ApiResult.Fail("connection reset");

    private readonly FakeTimeProvider _time = new(TestClock.FixedUtcNow);
    private readonly FakeSignalkClient _client;
    private readonly Server _server = new();
    private readonly Chart _chart = new();
    private readonly FakeToastService _toasts = new();
    private readonly List<AnchorNotice> _told = [];
    private readonly AnchorDropFlow _drop;
    private readonly StopNavigationFlow _stop;
    private readonly AnchorWatchFlow _flow;
    private readonly ServerAnchorController _drawing;
    private int _renders;
    private bool _isEditOpen;

    public AnchorWatchFlowTests()
    {
        _client = new() { Data = new(_time) };
        _client.Connect();
        _drop = new(_server, _client, _toasts, _time);
        _stop = Plotter.StopOf(_server.Course, _client, _ => { }, _time);
        _flow = NewFlow();
        _drawing = new(_chart.Source);
        _flow.Attach(_chart.Source, _drawing);
        // As the page does it.
        _drop.Changed += _flow.HandleDropChanged;
        _client.OnDataChanged += _flow.FollowMessage;
        _client.OnConnectionChanged += _flow.HandleConnectionChanged;
    }

    private AnchorWatchFlow NewFlow() => new(_server, _client, _drop, _stop, _toasts, _time, _told.Add,
        render: () =>
        {
            _renders++;
            return Task.CompletedTask;
        },
        isOtherEditOpen: () => _isEditOpen);

    /// <summary>How often the wait for a raise ended with the anchor still
    /// there.</summary>
    private int RaisesGivenUp => _told.Count(notice => notice is AnchorNotice.RaiseNotConfirmed);

    [After(Test)]
    public void Dispose()
    {
        _drop.Dispose();
        _stop.Dispose();
    }

    /// <summary>The server's side of the anchor and the course: notes every
    /// request, e.g. "radius 75", and does what is asked at once unless told
    /// otherwise.</summary>
    private sealed class Server : IAnchorAlarmApi
    {
        public Server() => Course = new()
        {
            Command = call =>
            {
                if (call != "clear") return null;
                Requests.Add("clear course");
                return CourseAnswer;
            },
        };

        public FakeCourseApi Course { get; }

        private readonly Dictionary<AnchorCommand, (TaskCompletionSource<ApiResult> Answer, bool IsCancellable)> _held = [];

        public List<string> Requests { get; } = [];

        /// <summary>What a command is answered with.</summary>
        public Dictionary<AnchorCommand, ApiResult> Answers { get; } = [];

        public Task<ApiResult> CourseAnswer { get; set; } = Task.FromResult(ApiResult.Ok);

        /// <summary>The next one of this command is answered when the test says
        /// so, or fails when it is cancelled. One that is not cancellable has its
        /// answer on the way already.</summary>
        public TaskCompletionSource<ApiResult> Hold(AnchorCommand command, bool isCancellable = true)
        {
            var answer = new TaskCompletionSource<ApiResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _held[command] = (answer, isCancellable);
            return answer;
        }

        private Task<ApiResult> Take(AnchorCommand command, string request, CancellationToken ct)
        {
            Requests.Add(request);
            if (!_held.Remove(command, out var held)) return Task.FromResult(Answers.GetValueOrDefault(command, ApiResult.Ok));
            if (held.IsCancellable) ct.Register(() => held.Answer.TrySetCanceled(ct));
            return held.Answer.Task;
        }

        public Task<ApiResult> DropAsync(CancellationToken ct = default) => Take(AnchorCommand.Drop, "drop", ct);
        public Task<ApiResult> RaiseAsync(CancellationToken ct = default) => Take(AnchorCommand.Raise, "raise", ct);
        public Task<ApiResult> SetMaxRadiusAsync(double radiusMeters, CancellationToken ct = default) =>
            Take(AnchorCommand.SetRadius, FormattableString.Invariant($"radius {radiusMeters}"), ct);
        public Task<ApiResult> SetPositionAsync(double latitude, double longitude, CancellationToken ct = default) =>
            Take(AnchorCommand.Move, FormattableString.Invariant($"move {latitude} {longitude}"), ct);
    }

    /// <summary>The anchor as the chart shows it.</summary>
    private sealed class Chart : IAnchorLayer
    {
        public IMapLayerSource Source { get; }
        public Chart() => Source = new FakeMapLayers(MapLayers.Silent with { Anchor = this });

        /// <summary>Where the pin is seen; null without an anchor.</summary>
        public double? Lat { get; private set; }
        public double Radius { get; private set; }
        public bool IsRaising { get; private set; }
        public bool HasHandle { get; private set; }
        public AnchorLatLng? AnchorDragPosition { get; private set; }

        /// <summary>It cannot show a raise, nor tell where the pin was dragged
        /// to.</summary>
        public bool IsBroken { get; set; }

        public void DragTo(double lat)
        {
            Lat = lat;
            AnchorDragPosition = new(lat, 8);
        }

        public void SetAnchor(double lat, double lon, double radiusMeters, bool incomplete)
        {
            ClearAnchor();
            (Lat, Radius) = (lat, radiusMeters);
        }

        public void ClearAnchor()
        {
            Lat = null;
            AnchorDragPosition = null;
            IsRaising = HasHandle = false;
        }

        public void SetAnchorRaising(bool raising)
        {
            ThrowIfBroken();
            IsRaising = raising;
        }

        public void SetAnchorMoveMode(bool enable)
        {
            ThrowIfBroken();
            HasHandle = enable;
            AnchorDragPosition = null;
        }

        public void SetAnchorPosition(double lat, double lon)
        {
            Lat = lat;
            AnchorDragPosition = null;
        }

        public AnchorLatLng? GetAnchorMovedLatLng()
        {
            ThrowIfBroken();
            return AnchorDragPosition;
        }

        public void UpdateAnchorRadius(double radiusMeters)
        {
            ThrowIfBroken();
            Radius = radiusMeters;
        }
        public void SetAnchorIncomplete(bool incomplete) { }

        private void ThrowIfBroken()
        {
            if (IsBroken) throw new InvalidOperationException("chart broke");
        }
    }

    // --- What the server sends ---

    private static readonly Action<NavigationData> Fix = d => d.ApplyPosition(47, 8);
    private static readonly Action<NavigationData> Course = d => d.ApplyCourseNextPointPosition(47.05, 8);
    private static readonly Action<NavigationData> NoAnchor = d => d.ClearAnchor();
    private static readonly Action<NavigationData> NoRadius = d => d.ClearAnchorRadius();
    private static readonly Action<NavigationData> Moved = Pin(MovedLat);
    private static readonly Action<NavigationData> Other = Pin(OtherLat);

    private static Action<NavigationData> Pin(double lat = PinLat) => d => d.ApplyAnchorPosition(lat, 8);
    private static Action<NavigationData> Radius(double meters) => d => d.Apply("navigation.anchor.maxRadius", meters);

    /// <summary>A message that the page has not drawn yet.</summary>
    private void Hear(params Action<NavigationData>[] changes)
    {
        foreach (var change in changes) change(_client.Data);
        _client.RaiseDataChanged();
    }

    /// <summary>A message, and the page's data tick after it.</summary>
    private Task ReceiveAsync(params Action<NavigationData>[] changes)
    {
        Hear(changes);
        _drawing.Sync(_client.Data);
        return _flow.FollowServerAsync();
    }

    /// <summary>No fix since a while: the last one is stale.</summary>
    private void LoseFix()
    {
        _time.Advance(InstrumentFreshness.PositionStaleAfter);
        _client.Data.RefreshFreshness();
    }

    private void Wait(double seconds) => _time.Advance(TimeSpan.FromSeconds(seconds));

    // --- What the helm does ---

    private async Task OpenDropPanelAsync()
    {
        await ReceiveAsync(Fix);
        await _flow.ToggleAsync();
        await AssertStepAsync(AnchorPanelStep.Drop);
    }

    /// <summary>An anchor is down that has no radius, and the panel for it is
    /// open.</summary>
    private async Task FirstArmAsync()
    {
        await ReceiveAsync(Pin());
        await AssertStepAsync(AnchorPanelStep.FirstArm);
    }

    /// <summary>An armed anchor, and the panel the helm opened for it.</summary>
    private async Task AdjustAsync()
    {
        await ReceiveAsync(Pin(), Radius(50));
        _flow.OpenRadiusPanel();
        await AssertStepAsync(AnchorPanelStep.Adjust);
    }

    private Task SetAsync(double meters = 75) => _flow.SetRadiusAsync(meters, isAuto: false);
    private Task SetOnAutoAsync() => _flow.SetRadiusAsync(20, isAuto: true);

    private void Drag(double lat = MovedLat)
    {
        _flow.SetMoving(true);
        _chart.DragTo(lat);
    }

    private void OpenEdit()
    {
        _flow.Suspend();
        _isEditOpen = true;
    }

    private void EndEdit() => _isEditOpen = false;

    // --- What came of it ---

    private async Task AssertStepAsync(AnchorPanelStep? step) => await Assert.That(_flow.Panel?.Step).IsEqualTo(step);

    /// <summary>All the helm was told, in this order.</summary>
    private async Task AssertToldAsync(params AnchorNotice[] notices) =>
        await Assert.That(string.Join('\n', _told)).IsEqualTo(string.Join('\n', notices.AsEnumerable()));

    /// <summary>All that was sent, in this order.</summary>
    private async Task AssertSentAsync(params string[] requests) =>
        await Assert.That(string.Join(", ", _server.Requests)).IsEqualTo(string.Join(", ", requests));

    private static AnchorNotice.Superseded Elsewhere(AnchorSuperseded why, bool isAnchorMoved = false) => new(why, isAnchorMoved);

    // --- Raise ---

    [Test]
    public async Task A_Raise_Is_Sent_Once_And_Dims_The_Anchor_Meanwhile()
    {
        await ReceiveAsync(Pin(), Radius(50));
        var answer = _server.Hold(AnchorCommand.Raise);

        var first = _flow.ToggleAsync();
        await Assert.That((_flow.IsRaising, _chart.IsRaising)).IsEqualTo((true, true));
        await _flow.ToggleAsync();
        answer.SetResult(ApiResult.Ok);
        await first;

        await AssertSentAsync("raise");
        await AssertToldAsync(new AnchorNotice.Raised());
        await Assert.That(_flow.IsRaising).IsFalse();
        // Until the anchor is gone.
        await Assert.That(_chart.IsRaising).IsTrue();
    }

    [Test]
    public async Task After_A_Refused_Raise_The_Anchor_Is_As_It_Was_And_Can_Be_Raised()
    {
        _server.Answers[AnchorCommand.Raise] = Refused;
        await ReceiveAsync(Pin(), Radius(50));

        await _flow.ToggleAsync();
        await AssertToldAsync(new AnchorNotice.Failed(AnchorCommand.Raise, Refused));
        await Assert.That(_chart.IsRaising).IsFalse();

        await _flow.ToggleAsync();
        await AssertSentAsync("raise", "raise");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Raise_Without_An_Answer_Says_So_And_Then_What_Became_Of_The_Anchor(bool isGone)
    {
        await ReceiveAsync(Pin(), Radius(50));
        var answer = _server.Hold(AnchorCommand.Raise);
        var raising = _flow.ToggleAsync();
        // A timeout comes later than the wait for the anchor to go.
        Wait(6);
        await ReceiveAsync();
        await Assert.That((RaisesGivenUp, _chart.IsRaising)).IsEqualTo((1, false));

        answer.SetResult(NoAnswer);
        await raising;
        await Assert.That(_told).Contains(new AnchorNotice.RaiseUnanswered(IsSetStopped: false));
        await Assert.That(_chart.IsRaising).IsTrue();

        if (!isGone) Wait(6);
        await ReceiveAsync(isGone ? [NoAnchor] : []);
        await Assert.That(_told.Contains(new AnchorNotice.Raised())).IsEqualTo(isGone);
        await Assert.That((RaisesGivenUp, _chart.IsRaising)).IsEqualTo((isGone ? 1 : 2, false));
        // Known by now: what happens to it later is not this raise.
        await ReceiveAsync(NoAnchor);
        await Assert.That(_told.Contains(new AnchorNotice.Raised())).IsEqualTo(isGone);
    }

    [Test]
    public async Task A_Raise_Is_Given_Up_Once_When_The_Anchor_Is_There_For_More_Than_Five_Seconds()
    {
        await ReceiveAsync(Pin(), Radius(50));
        await _flow.ToggleAsync();

        Wait(5);
        Hear();
        await Assert.That((RaisesGivenUp, _chart.IsRaising)).IsEqualTo((0, true));
        Wait(0.001);
        Hear();
        await Assert.That((RaisesGivenUp, _chart.IsRaising)).IsEqualTo((1, false));
        Wait(20);
        Hear();
        await Assert.That(RaisesGivenUp).IsEqualTo(1);
    }

    [Test]
    public async Task The_Wait_For_A_Raise_Starts_Anew_When_The_Link_Goes_And_When_It_Is_Back()
    {
        await ReceiveAsync(Pin(), Radius(50));
        await _flow.ToggleAsync();
        Wait(4);
        _client.Disconnect();
        // Nobody knows what became of the anchor.
        Wait(20);
        Hear();
        await Assert.That((RaisesGivenUp, _chart.IsRaising)).IsEqualTo((0, true));

        _client.Connect();
        Wait(5);
        Hear();
        await Assert.That(RaisesGivenUp).IsEqualTo(0);
        Wait(1);
        Hear();
        await Assert.That((RaisesGivenUp, _chart.IsRaising)).IsEqualTo((1, false));

        // No raise is out: nothing to wait for.
        _client.Disconnect();
        _client.Connect();
        Wait(20);
        Hear();
        await Assert.That(RaisesGivenUp).IsEqualTo(1);
    }

    [Test]
    public async Task The_Reminder_Of_The_Radius_Waits_For_A_Raise_Under_Way()
    {
        await ReceiveAsync(Pin(), Radius(50));
        var answer = _server.Hold(AnchorCommand.Raise);
        var raising = _flow.ToggleAsync();
        await ReceiveAsync(NoRadius);
        await AssertStepAsync(null);

        answer.SetResult(Refused);
        await raising;
        await ReceiveAsync();

        await AssertStepAsync(AnchorPanelStep.FirstArm);
    }

    [Test]
    public async Task A_Raise_Stops_A_Move_That_Is_Out_And_Its_Radius()
    {
        await AdjustAsync();
        _server.Hold(AnchorCommand.Move);
        Drag();
        var setting = SetAsync();

        await _flow.ToggleAsync();
        await setting;

        await AssertSentAsync("move 47.0005 8", "raise");
        await ReceiveAsync(NoAnchor);
        await AssertStepAsync(null);
        await AssertToldAsync(new AnchorNotice.Raised());
    }

    [Test]
    public async Task A_Refused_Raise_Says_That_It_Stopped_A_Radius_Which_Can_Be_Set_Again()
    {
        await AdjustAsync();
        _server.Hold(AnchorCommand.SetRadius);
        _server.Answers[AnchorCommand.Raise] = Refused;
        var setting = SetAsync();

        await _flow.ToggleAsync();
        await setting;

        await AssertToldAsync(new AnchorNotice.Failed(AnchorCommand.Raise, Refused, IsSetStopped: true));
        await SetAsync();
        await AssertSentAsync("radius 75", "raise", "radius 75");
        await AssertStepAsync(null);
    }

    [Test]
    public async Task A_Raise_Without_An_Answer_Says_That_It_Stopped_A_Radius()
    {
        await AdjustAsync();
        _server.Hold(AnchorCommand.SetRadius);
        _server.Answers[AnchorCommand.Raise] = NoAnswer;
        var setting = SetAsync();

        await _flow.ToggleAsync();
        await setting;

        await AssertToldAsync(new AnchorNotice.RaiseUnanswered(IsSetStopped: true));
    }

    [Test]
    public async Task No_Radius_Follows_A_Raise_Until_The_Server_Showed_What_Became_Of_It()
    {
        await AdjustAsync();
        var answer = _server.Hold(AnchorCommand.Raise);
        var raising = _flow.ToggleAsync();

        await SetAsync();
        await AssertToldAsync(new AnchorNotice.RaiseInProgress());
        // An answer that takes longer than the wait for the anchor to go.
        Wait(6);
        await ReceiveAsync();
        await SetAsync();
        answer.SetResult(ApiResult.Ok);
        await raising;
        await SetAsync();
        await AssertSentAsync("raise");

        // Still there after another wait: the radius can be set.
        Wait(6);
        await ReceiveAsync();
        await SetAsync();
        await AssertSentAsync("raise", "radius 75");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Refused_Raise_Of_An_Anchor_That_Went_Meanwhile_Says_That_It_Is_Gone(bool isPanelOpen)
    {
        await AdjustAsync();
        if (!isPanelOpen) _flow.Close();
        var answer = _server.Hold(AnchorCommand.Raise);
        var raising = _flow.ToggleAsync();
        await ReceiveAsync(NoAnchor);

        answer.SetResult(Refused);
        await raising;
        await ReceiveAsync();

        await AssertToldAsync(new AnchorNotice.Failed(AnchorCommand.Raise, Refused, IsAnchorGone: true));
        await AssertStepAsync(null);
    }

    [Test]
    public async Task A_Refused_Raise_Says_Once_That_The_Anchor_Is_Gone_Though_Its_Message_Is_Still_Due()
    {
        await AdjustAsync();
        var answer = _server.Hold(AnchorCommand.Raise);
        var raising = _flow.ToggleAsync();
        NoAnchor(_client.Data);

        answer.SetResult(Refused);
        await raising;
        await ReceiveAsync();

        await AssertToldAsync(new AnchorNotice.Failed(AnchorCommand.Raise, Refused, IsAnchorGone: true));
        await AssertStepAsync(null);
    }

    [Test]
    public async Task An_Unanswered_Raise_Is_Said_To_Be_Through_Once_Also_During_A_Second_Try()
    {
        await ReceiveAsync(Pin(), Radius(50));
        _server.Answers[AnchorCommand.Raise] = NoAnswer;
        await _flow.ToggleAsync();
        var answer = _server.Hold(AnchorCommand.Raise);
        var again = _flow.ToggleAsync();

        await ReceiveAsync(NoAnchor);
        await ReceiveAsync();

        await AssertToldAsync(new AnchorNotice.RaiseUnanswered(false), new AnchorNotice.Raised());
        answer.SetResult(ApiResult.Ok);
        await again;
    }

    [Test]
    public async Task A_Refused_Raise_Says_That_Another_Anchor_Is_Down_By_Now()
    {
        await ReceiveAsync(Pin(), Radius(50));
        var answer = _server.Hold(AnchorCommand.Raise);
        var raising = _flow.ToggleAsync();
        await ReceiveAsync(NoAnchor);
        await ReceiveAsync(Other, Radius(40));

        answer.SetResult(Refused);
        await raising;

        await AssertToldAsync(new AnchorNotice.Failed(AnchorCommand.Raise, Refused, IsAnchorReplaced: true));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_Anchor_That_Goes_After_An_Unanswered_And_A_Refused_Raise_Was_Raised_By_Us(bool isSeenBetween)
    {
        await AdjustAsync();
        _server.Answers[AnchorCommand.Raise] = NoAnswer;
        await _flow.ToggleAsync();
        _server.Answers[AnchorCommand.Raise] = Refused;
        await _flow.ToggleAsync();
        await Assert.That(_chart.IsRaising).IsTrue();
        if (isSeenBetween) await ReceiveAsync();

        await ReceiveAsync(NoAnchor);

        await AssertToldAsync(new AnchorNotice.RaiseUnanswered(IsSetStopped: false),
            new AnchorNotice.Failed(AnchorCommand.Raise, Refused), new AnchorNotice.Raised());
        await AssertStepAsync(null);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Raise_Is_Through_Though_A_New_Anchor_Follows_Before_The_Page_Draws(bool isAnswered)
    {
        await ReceiveAsync(Pin(), Radius(50));
        var answer = _server.Hold(AnchorCommand.Raise);
        var raising = _flow.ToggleAsync();
        if (!isAnswered)
        {
            answer.SetResult(NoAnswer);
            await raising;
        }

        Hear(NoAnchor);
        Hear(Other);
        if (isAnswered)
        {
            answer.SetResult(ApiResult.Ok);
            await raising;
        }
        await ReceiveAsync();

        await AssertStepAsync(AnchorPanelStep.FirstArm);
        await Assert.That((_chart.Lat, _chart.IsRaising)).IsEqualTo((OtherLat, false));
        await AssertToldAsync(isAnswered
            ? [new AnchorNotice.Raised()]
            : [new AnchorNotice.RaiseUnanswered(IsSetStopped: false), new AnchorNotice.Raised()]);
        // Nothing is waited for any more.
        Wait(20);
        Hear();
        await Assert.That(RaisesGivenUp).IsEqualTo(0);
    }

    [Test]
    public async Task A_Raise_Is_Sent_And_Answered_Though_The_Chart_Fails()
    {
        await ReceiveAsync(Pin(), Radius(50));
        _chart.IsBroken = true;

        await _flow.ToggleAsync();

        await AssertSentAsync("raise");
        await AssertToldAsync(new AnchorNotice.Raised());
        await Assert.That(_toasts.Shown).Contains((ToastLevel.Error, "Show anchor raising failed"));
    }

    // --- Drop ---

    [Test]
    public async Task Without_A_Fix_There_Is_No_Drop()
    {
        await _flow.ToggleAsync();

        await AssertToldAsync(new AnchorNotice.NoFix());
        await AssertStepAsync(null);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task On_A_Stale_Fix_There_Is_No_Drop(bool isPanelOpen)
    {
        if (isPanelOpen) await OpenDropPanelAsync();
        else await ReceiveAsync(Fix);
        LoseFix();

        await (isPanelOpen ? _flow.DropAsync() : _flow.ToggleAsync());

        await AssertToldAsync(new AnchorNotice.NoFix());
        await AssertStepAsync(isPanelOpen ? AnchorPanelStep.Drop : null);
        await AssertSentAsync();
    }

    [Test]
    public async Task On_A_Stale_Fix_The_Radius_Can_Be_Set_And_The_Anchor_Raised()
    {
        await ReceiveAsync(Fix);
        await AdjustAsync();
        LoseFix();

        await SetAsync();
        await _flow.ToggleAsync();

        await AssertSentAsync("radius 75", "raise");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Drop_That_Is_Down_Asks_For_The_Radius_And_Stops_The_Course(bool isCourseStopped)
    {
        await OpenDropPanelAsync();
        Hear(Course);
        if (!isCourseStopped) _server.CourseAnswer = Task.FromResult(Refused);

        await _flow.DropAsync();

        await AssertSentAsync("raise", "drop", "clear course");
        await AssertToldAsync(isCourseStopped
            ? [new AnchorNotice.Dropped(IsArmed: false)]
            : [new AnchorNotice.Dropped(IsArmed: false), new AnchorNotice.CourseNotStopped("no")]);
        var panel = _flow.Panel!;
        // Step 2 of the drop is not to be skipped: no way to close it.
        await Assert.That((panel.Step, panel.CanClose, panel.IsAutoPicked, panel.RadiusMeters))
            .IsEqualTo((AnchorPanelStep.FirstArm, false, true, null));
    }

    [Test]
    public async Task A_Refused_Drop_Leaves_The_Course_And_Can_Be_Tried_Again()
    {
        await OpenDropPanelAsync();
        Hear(Course);
        _server.Answers[AnchorCommand.Drop] = Refused;

        await _flow.DropAsync();
        await AssertToldAsync(new AnchorNotice.Failed(AnchorCommand.Drop, Refused));
        await AssertStepAsync(AnchorPanelStep.Drop);

        await _flow.DropAsync();
        await AssertSentAsync("raise", "drop", "raise", "drop");
    }

    [Test]
    public async Task An_Unanswered_Drop_Leaves_The_Course_And_Leads_To_The_Radius_Once_The_Anchor_Is_There()
    {
        await OpenDropPanelAsync();
        Hear(Course);
        _server.Answers[AnchorCommand.Drop] = NoAnswer;

        await _flow.DropAsync();

        await AssertToldAsync(new AnchorNotice.DropUnanswered(IsCourseActive: true));
        await AssertStepAsync(null);
        await ReceiveAsync(Pin());
        await AssertStepAsync(AnchorPanelStep.FirstArm);
        await AssertSentAsync("raise", "drop");
    }

    [Test]
    public async Task An_Anchor_Armed_Elsewhere_While_A_Drop_Gets_No_Answer_Is_Not_Taken_For_It()
    {
        await OpenDropPanelAsync();
        Hear(Course);
        var answer = _server.Hold(AnchorCommand.Drop);
        var dropping = _flow.DropAsync();
        await ReceiveAsync(Pin(), Radius(40));

        answer.SetResult(NoAnswer);
        await dropping;

        await AssertToldAsync(new AnchorNotice.DroppedElsewhere(IsCourseActive: true));
        await AssertStepAsync(null);
        await AssertSentAsync("raise", "drop");
    }

    [Test]
    public async Task An_Anchor_Seen_Before_Its_Drop_Fails_Without_An_Answer_Is_Down()
    {
        await OpenDropPanelAsync();
        var answer = _server.Hold(AnchorCommand.Drop);
        var dropping = _flow.DropAsync();
        await ReceiveAsync(Pin());
        await AssertStepAsync(AnchorPanelStep.Drop);

        answer.SetResult(NoAnswer);
        await dropping;

        await AssertStepAsync(AnchorPanelStep.FirstArm);
        await AssertToldAsync(new AnchorNotice.Dropped(IsArmed: false));
    }

    [Test]
    public async Task A_Drop_That_Another_Visit_Of_The_Page_Armed_Needs_No_Radius()
    {
        await OpenDropPanelAsync();
        var answer = _server.Hold(AnchorCommand.Drop);
        var dropping = _flow.DropAsync();
        _drop.OwnRadius = 40;
        await ReceiveAsync(Pin(), Radius(40));

        answer.SetResult(ApiResult.Ok);
        await dropping;
        await ReceiveAsync();

        await AssertToldAsync(new AnchorNotice.Dropped(IsArmed: true));
        await AssertStepAsync(null);
    }

    [Test]
    public async Task An_Anchor_Armed_Elsewhere_Closes_The_Drop_Panel()
    {
        await OpenDropPanelAsync();

        await ReceiveAsync(Pin(), Radius(40));

        await AssertToldAsync(new AnchorNotice.DroppedElsewhere());
        await AssertStepAsync(null);
    }

    [Test]
    public async Task An_Anchor_Dropped_Elsewhere_Turns_The_Drop_Panel_Into_Its_Radius()
    {
        await OpenDropPanelAsync();

        await ReceiveAsync(Pin());

        await AssertStepAsync(AnchorPanelStep.FirstArm);
        await AssertToldAsync();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Drop_Tapped_Before_The_Panel_Followed_An_Anchor_From_Elsewhere_Is_Not_Sent(bool isArmed)
    {
        await OpenDropPanelAsync();
        Hear(isArmed ? [Pin(), Radius(40)] : [Pin()]);

        await _flow.DropAsync();

        await AssertSentAsync();
        await AssertStepAsync(isArmed ? null : AnchorPanelStep.FirstArm);
        await AssertToldAsync(isArmed ? [new AnchorNotice.DroppedElsewhere()] : []);
    }

    [Test]
    public async Task A_Tap_While_The_Drop_Waits_For_Its_Position_Offers_The_Radius_With_A_Way_Out()
    {
        await OpenDropPanelAsync();
        await _flow.DropAsync();

        await _flow.ToggleAsync();

        await AssertToldAsync(new AnchorNotice.Dropped(IsArmed: false), new AnchorNotice.DropPending());
        await AssertSentAsync("raise", "drop");
        await Assert.That(_flow.Panel!.CanClose).IsTrue();
        _flow.Close();
        await AssertStepAsync(null);
        // The panel comes back with the pin, as a reminder.
        await ReceiveAsync(Pin());
        await AssertStepAsync(AnchorPanelStep.FirstArm);
    }

    [Test]
    public async Task While_A_Drop_Is_Asked_For_No_Second_One_Is_Sent()
    {
        await OpenDropPanelAsync();
        var answer = _server.Hold(AnchorCommand.Drop);
        var dropping = _flow.DropAsync();

        await _flow.ToggleAsync();
        await _flow.DropAsync();

        await AssertToldAsync(new AnchorNotice.DropInProgress());
        answer.SetResult(ApiResult.Ok);
        await dropping;
        await AssertSentAsync("raise", "drop");
    }

    [Test]
    public async Task While_A_Drop_From_An_Earlier_Visit_Is_Asked_For_The_Panel_Sends_None()
    {
        await OpenDropPanelAsync();
        await ReceiveAsync(Course);
        var answer = _server.Hold(AnchorCommand.Drop);
        var earlier = _drop.DropAsync();

        await _flow.DropAsync();

        await AssertToldAsync(new AnchorNotice.DropInProgress());
        await AssertStepAsync(AnchorPanelStep.Drop);
        answer.SetResult(ApiResult.Ok);
        await earlier;
        await AssertSentAsync("raise", "drop");
    }

    [Test]
    public async Task A_Radius_Previewed_For_A_Drop_That_Never_Arrives_Is_Not_Shown_On_The_Next_Anchor()
    {
        await OpenDropPanelAsync();
        await _flow.DropAsync();
        _flow.PreviewRadius(75);

        for (int i = 0; i < AnchorDropFlow.LinkSeconds; i++) Wait(1);
        await AssertStepAsync(null);

        await ReceiveAsync(Pin());
        await Assert.That(_chart.Radius).IsEqualTo(ServerAnchorController.PlaceholderRadiusMeters);
    }

    [Test]
    public async Task A_Radius_May_Follow_The_Drop_At_Once_Unless_One_Came_From_Elsewhere()
    {
        var badGateway = ApiResult.Fail("bad gateway", 502);
        _server.Answers[AnchorCommand.SetRadius] = badGateway;
        await OpenDropPanelAsync();
        await _flow.DropAsync();

        await SetAsync();
        await AssertSentAsync("raise", "drop", "radius 75");
        await ReceiveAsync(Radius(40));
        await SetAsync();

        await AssertSentAsync("raise", "drop", "radius 75");
        await AssertStepAsync(null);
        await AssertToldAsync(new AnchorNotice.Dropped(IsArmed: false),
            new AnchorNotice.Failed(AnchorCommand.SetRadius, badGateway), Elsewhere(AnchorSuperseded.SetElsewhere));
    }

    [Test]
    public async Task A_Radius_Does_Not_Wait_For_The_Course_To_Be_Cleared()
    {
        await OpenDropPanelAsync();
        Hear(Course);
        var cleared = new TaskCompletionSource<ApiResult>();
        _server.CourseAnswer = cleared.Task;
        int renders = _renders;

        var dropping = _flow.DropAsync();
        await AssertStepAsync(AnchorPanelStep.FirstArm);
        await Assert.That(_renders).IsGreaterThan(renders);
        await SetAsync();

        await AssertSentAsync("raise", "drop", "clear course", "radius 75");
        await AssertStepAsync(null);
        cleared.SetResult(ApiResult.Ok);
        await dropping;
    }

    [Test]
    public async Task A_Drop_Survives_A_Reconnect_While_Its_Position_Is_Due()
    {
        await OpenDropPanelAsync();
        await _flow.DropAsync();

        _client.Disconnect();
        _client.Connect();
        await ReceiveAsync(Fix);
        await AssertStepAsync(AnchorPanelStep.FirstArm);
        await ReceiveAsync(Pin());
        await SetAsync(30);
        await ReceiveAsync(Radius(30));

        await AssertSentAsync("raise", "drop", "radius 30");
        await AssertStepAsync(null);
        await AssertToldAsync(new AnchorNotice.Dropped(IsArmed: false));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Dropped_Anchor_Moved_After_It_Arrived_Is_Armed_Only_When_The_Move_Is_Ours(bool isOurs)
    {
        await OpenDropPanelAsync();
        await _flow.DropAsync();
        await ReceiveAsync(Pin());
        if (isOurs)
        {
            _server.Answers[AnchorCommand.SetRadius] = Refused;
            Drag();
            await SetAsync();
            _server.Answers.Clear();
        }
        int sent = _server.Requests.Count;

        await ReceiveAsync(Moved);
        await SetAsync();

        await Assert.That(_server.Requests.Count).IsEqualTo(isOurs ? sent + 1 : sent);
        await Assert.That(_told.Contains(Elsewhere(AnchorSuperseded.MovedElsewhere))).IsEqualTo(!isOurs);
    }

    // --- Set, first radius ---

    [Test]
    public async Task While_A_Radius_Is_Out_Neither_A_Second_One_Nor_A_Move_Starts()
    {
        await FirstArmAsync();
        var answer = _server.Hold(AnchorCommand.SetRadius);

        var first = SetAsync();
        await SetAsync();
        _flow.SetMoving(true);
        await Assert.That((_flow.IsBusy, _flow.IsMoving)).IsEqualTo((true, false));
        answer.SetResult(ApiResult.Ok);
        await first;

        await AssertSentAsync("radius 75");
        await AssertStepAsync(null);
        await Assert.That(_flow.IsBusy).IsFalse();
    }

    [Test]
    public async Task An_Anchor_Armed_Elsewhere_Closes_The_Panel_Of_Its_First_Radius()
    {
        await FirstArmAsync();

        await ReceiveAsync(Radius(40));

        await AssertStepAsync(null);
        await AssertToldAsync(Elsewhere(AnchorSuperseded.SetElsewhere));
    }

    [Test]
    public async Task An_Anchor_Raised_Elsewhere_While_Its_Radius_Is_Written_Closes_The_Panel()
    {
        await FirstArmAsync();
        _server.Hold(AnchorCommand.SetRadius);
        var setting = SetAsync();

        await ReceiveAsync(NoAnchor);
        await AssertStepAsync(null);
        await setting;

        await AssertStepAsync(null);
        await AssertToldAsync(new AnchorNotice.AnchorGone());
    }

    [Test]
    public async Task A_Tap_That_Comes_After_Its_Panel_Closed_Does_Nothing()
    {
        await AdjustAsync();
        _flow.Close();

        await SetAsync();
        await _flow.DropAsync();
        _flow.SetMoving(true);
        _flow.PreviewRadius(75);

        await AssertSentAsync();
        await Assert.That((_chart.HasHandle, _chart.Radius)).IsEqualTo((false, 50));
    }

    [Test]
    public async Task A_Closed_Panel_Stays_Closed_For_Its_Pin_And_Returns_For_Another()
    {
        await FirstArmAsync();

        _flow.Close();
        await ReceiveAsync();
        await AssertStepAsync(null);

        await ReceiveAsync(Other);
        await AssertStepAsync(AnchorPanelStep.FirstArm);
    }

    [Test]
    public async Task A_Radius_Set_Without_An_Answer_Is_Not_Taken_For_One_Set_Elsewhere()
    {
        await FirstArmAsync();
        _server.Answers[AnchorCommand.SetRadius] = NoAnswer;
        await SetAsync();
        await AssertStepAsync(AnchorPanelStep.FirstArm);

        await ReceiveAsync(Radius(75));

        await AssertStepAsync(null);
        await AssertToldAsync(new AnchorNotice.Failed(AnchorCommand.SetRadius, NoAnswer));
    }

    [Test]
    public async Task A_Radius_Written_While_An_Edit_Replaced_Its_Panel_Closes_The_Next_One_Without_A_Warning()
    {
        await FirstArmAsync();
        var answer = _server.Hold(AnchorCommand.SetRadius);
        var setting = SetAsync();
        OpenEdit();
        await ReceiveAsync();
        await AssertStepAsync(null);
        EndEdit();
        await ReceiveAsync();
        await AssertStepAsync(AnchorPanelStep.FirstArm);
        await Assert.That(_flow.IsBusy).IsTrue();

        answer.SetResult(ApiResult.Ok);
        await setting;
        await AssertStepAsync(AnchorPanelStep.FirstArm);
        await ReceiveAsync(Radius(75));

        await AssertStepAsync(null);
        await AssertSentAsync("radius 75");
        await AssertToldAsync();
    }

    // --- Set, armed anchor ---

    [Test]
    public async Task A_Radius_Changed_Elsewhere_Is_Said_While_The_Panel_Is_Open_But_Not_One_That_Is_The_Same()
    {
        await AdjustAsync();

        await ReceiveAsync(Radius(50.2));
        await Assert.That(_flow.Panel!.RadiusMeters).IsEqualTo(50.2);
        await AssertToldAsync();

        await ReceiveAsync(Radius(80));
        await Assert.That(_flow.Panel!.RadiusMeters).IsEqualTo(80);
        await AssertToldAsync(new AnchorNotice.RadiusChanged(80));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_First_Change_After_Our_Own_Radius_Is_Not_From_Elsewhere_But_The_Next_One_Is(bool isAnswered)
    {
        await AdjustAsync();
        if (!isAnswered) _server.Answers[AnchorCommand.SetRadius] = NoAnswer;
        await SetAsync();
        // Without an answer the panel stays, to try again.
        await AssertStepAsync(isAnswered ? null : AnchorPanelStep.Adjust);
        _flow.Close();
        _flow.OpenRadiusPanel();
        _told.Clear();

        await ReceiveAsync(Radius(75));
        await AssertToldAsync();
        await ReceiveAsync(Radius(50));
        await ReceiveAsync(Radius(75));

        await AssertToldAsync(new AnchorNotice.RadiusChanged(50), new AnchorNotice.RadiusChanged(75));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task After_Set_On_Auto_The_Panel_Starts_On_A_Radius_Set_Elsewhere_Since(bool isPanelOpen)
    {
        await AdjustAsync();
        await SetOnAutoAsync();
        await ReceiveAsync(Radius(20));

        if (isPanelOpen) _flow.OpenRadiusPanel();
        await ReceiveAsync(Radius(80));
        if (!isPanelOpen) _flow.OpenRadiusPanel();

        await Assert.That((_flow.Panel!.IsAutoPicked, _flow.Panel.RadiusMeters)).IsEqualTo((false, 80));
    }

    [Test]
    public async Task After_A_Lost_Set_On_Auto_The_Panel_Starts_On_A_Radius_Set_Elsewhere_Since()
    {
        await AdjustAsync();
        _server.Answers[AnchorCommand.SetRadius] = NoAnswer;
        await SetOnAutoAsync();
        _flow.Close();
        await ReceiveAsync(Radius(80));

        _flow.OpenRadiusPanel();

        await Assert.That((_flow.Panel!.IsAutoPicked, _flow.Panel.RadiusMeters)).IsEqualTo((false, 80));
    }

    [Test]
    public async Task After_Set_On_Auto_The_Panel_Starts_On_Auto_Also_Before_The_Radius_Arrives()
    {
        await AdjustAsync();
        await SetOnAutoAsync();
        // A tick before the server's echo.
        await ReceiveAsync();

        _flow.OpenRadiusPanel();
        await Assert.That(_flow.Panel!.IsAutoPicked).IsTrue();
        _flow.Close();
        await ReceiveAsync(Radius(20));

        _flow.OpenRadiusPanel();
        await Assert.That(_flow.Panel!.IsAutoPicked).IsTrue();
    }

    [Test]
    public async Task A_Radius_Picked_After_Auto_Is_Kept_Also_When_Its_Answer_Was_Lost()
    {
        await AdjustAsync();
        await SetOnAutoAsync();
        await ReceiveAsync(Radius(20));
        _server.Answers[AnchorCommand.SetRadius] = NoAnswer;
        _flow.OpenRadiusPanel();
        await SetAsync();
        _flow.Close();
        await ReceiveAsync(Radius(75));

        _flow.OpenRadiusPanel();

        await Assert.That((_flow.Panel!.IsAutoPicked, _flow.Panel.RadiusMeters)).IsEqualTo((false, 75));
    }

    [Test]
    public async Task A_Radius_Answered_After_Its_Anchor_Is_Gone_Is_Not_Ours_On_The_Next_One()
    {
        await AdjustAsync();
        var answer = _server.Hold(AnchorCommand.SetRadius, isCancellable: false);
        var setting = SetAsync();
        await ReceiveAsync(NoAnchor);
        answer.SetResult(ApiResult.Ok);
        await setting;

        await AdjustAsync();
        await ReceiveAsync(Radius(75));

        await AssertToldAsync(new AnchorNotice.AnchorGone(), new AnchorNotice.RadiusChanged(75));
    }

    [Test]
    public async Task A_Radius_Cleared_Elsewhere_Closes_The_Panel_And_Asks_For_A_New_One()
    {
        await AdjustAsync();
        var before = _flow.Panel;

        await ReceiveAsync(NoRadius);

        await AssertToldAsync(Elsewhere(AnchorSuperseded.ClearedElsewhere));
        await AssertStepAsync(AnchorPanelStep.FirstArm);
        await Assert.That(_flow.Panel).IsNotSameReferenceAs(before);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Previewed_Radius_Goes_From_The_Ring_With_Its_Panel(bool isSet)
    {
        await AdjustAsync();
        _flow.PreviewRadius(75);
        await Assert.That(_chart.Radius).IsEqualTo(75);

        if (isSet) await SetAsync();
        else _flow.Close();

        // The server's, until it sends another.
        await Assert.That(_chart.Radius).IsEqualTo(50);
    }

    // --- Move ---

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Move_Is_Sent_Before_The_Radius(bool isArmed)
    {
        await (isArmed ? AdjustAsync() : FirstArmAsync());
        await Assert.That(_flow.PendingPin).IsNull();
        Drag();
        await Assert.That(_flow.PendingPin).IsEqualTo((MovedLat, 8.0));

        await SetAsync();

        await AssertSentAsync("move 47.0005 8", "radius 75");
        await AssertToldAsync(new AnchorNotice.Moved());
        await AssertStepAsync(null);
        await Assert.That((_flow.IsMoving, _chart.HasHandle, _chart.Lat)).IsEqualTo((false, false, MovedLat));
        // Where the server has it, also when it answered with a move it did not make.
        await ReceiveAsync();
        await Assert.That(_chart.Lat).IsEqualTo(PinLat);
    }

    [Test]
    [Arguments(PinLat + 0.000004)]     // less than half a metre
    [Arguments(double.NaN)]
    public async Task A_Drag_To_The_Same_Or_No_Position_Is_No_Move_And_The_Radius_Is_Set(double latitude)
    {
        await AdjustAsync();
        Drag(latitude);
        await Assert.That(_flow.PendingPin).IsNull();

        await SetAsync();

        await AssertSentAsync("radius 75");
        await AssertStepAsync(null);
        await Assert.That(_chart.HasHandle).IsFalse();
    }

    [Test]
    public async Task A_Move_That_Is_Out_When_The_Anchor_Is_Raised_Elsewhere_Sets_No_Radius()
    {
        await FirstArmAsync();
        _server.Hold(AnchorCommand.Move);
        Drag();
        var setting = SetAsync();

        await ReceiveAsync(NoAnchor);
        await AssertStepAsync(null);
        await setting;

        await AssertSentAsync("move 47.0005 8");
        await AssertToldAsync(new AnchorNotice.AnchorGone());
        // The handle goes with its anchor.
        await Assert.That((_chart.Lat, _chart.HasHandle)).IsEqualTo((null, false));
    }

    [Test]
    [Arguments(AnchorCommand.Move, false)]
    [Arguments(AnchorCommand.SetRadius, false)]
    [Arguments(AnchorCommand.SetRadius, true)]
    public async Task A_Set_Whose_Panel_An_Edit_Closed_Says_That_The_Anchor_Is_Gone(AnchorCommand command, bool isAnswered)
    {
        await AdjustAsync();
        var answer = _server.Hold(command, isCancellable: !isAnswered);
        if (command == AnchorCommand.Move) Drag();
        var setting = SetAsync();
        OpenEdit();

        await ReceiveAsync(NoAnchor);
        if (isAnswered) answer.SetResult(ApiResult.Ok);
        await setting;

        await AssertToldAsync(new AnchorNotice.AnchorGone());
    }

    [Test]
    public async Task An_Anchor_Armed_Elsewhere_After_Ours_Was_Raised_During_Our_Move_Keeps_Its_Radius()
    {
        await AdjustAsync();
        _server.Hold(AnchorCommand.Move);
        Drag();
        var setting = SetAsync();

        Hear(NoAnchor);
        Hear(Other, Radius(40));
        await setting;

        await AssertSentAsync("move 47.0005 8");
        await AssertToldAsync(new AnchorNotice.AnchorGone());
    }

    [Test]
    public async Task A_Refused_Move_Sends_No_Radius_And_Keeps_The_Drag()
    {
        await FirstArmAsync();
        _server.Answers[AnchorCommand.Move] = Refused;
        Drag();

        await SetAsync();

        await AssertToldAsync(new AnchorNotice.Failed(AnchorCommand.Move, Refused));
        await AssertSentAsync("move 47.0005 8");
        await Assert.That((_flow.IsMoving, _flow.PendingPin)).IsEqualTo((true, (MovedLat, 8.0)));
    }

    [Test]
    public async Task A_Drag_That_Cannot_Be_Read_Sends_Nothing()
    {
        await FirstArmAsync();
        Drag();
        _chart.IsBroken = true;

        await SetAsync();

        await AssertSentAsync();
        await Assert.That(_flow.IsMoving).IsTrue();
        await Assert.That(_toasts.Shown).Contains((ToastLevel.Error, "Read moved anchor position failed"));
    }

    [Test]
    public async Task What_The_Chart_Fails_To_Show_Is_Said_And_Holds_Nothing_Up()
    {
        await AdjustAsync();
        _flow.PreviewRadius(60);
        Drag();
        var answer = _server.Hold(AnchorCommand.Move);
        var setting = SetAsync();
        _chart.IsBroken = true;
        answer.SetResult(ApiResult.Ok);
        await setting;
        _flow.OpenRadiusPanel();
        _flow.PreviewRadius(75);
        _flow.SetMoving(true);
        _flow.SetMoving(false);
        _flow.Close();

        await AssertSentAsync("move 47.0005 8", "radius 75");
        await Assert.That(_toasts.Shown.Select(toast => toast.Message).Distinct()).IsEquivalentTo(new[]
        {
            "Clear anchor move handle failed", "End anchor preview failed", "Preview anchor radius failed",
            "Enable anchor move failed", "Cancel anchor move failed",
        });
    }

    [Test]
    public async Task A_Chart_That_Cannot_Tell_Where_The_Pin_Is_Holds_No_Radius_Up_Without_A_Move()
    {
        await AdjustAsync();
        _chart.IsBroken = true;

        await SetAsync();

        await AssertSentAsync("radius 75");
    }

    [Test]
    public async Task A_Drag_Ends_With_An_Anchor_That_Goes()
    {
        await AdjustAsync();
        Drag();

        await ReceiveAsync(NoAnchor);

        await Assert.That(_flow.IsMoving).IsFalse();
    }

    [Test]
    public async Task A_Drag_Ends_With_The_Drop_Panel_That_Takes_Its_Place()
    {
        await AdjustAsync();
        await ReceiveAsync(Fix);
        Drag();
        NoAnchor(_client.Data);

        await _flow.ToggleAsync();

        await AssertStepAsync(AnchorPanelStep.Drop);
        await Assert.That(_flow.IsMoving).IsFalse();
    }

    [Test]
    public async Task A_Change_Of_The_Drop_Closes_No_Panel_Of_An_Anchor_That_Is_There_Or_Due()
    {
        await OpenDropPanelAsync();
        await _flow.DropAsync();
        _flow.HandleDropChanged();
        await AssertStepAsync(AnchorPanelStep.FirstArm);

        await ReceiveAsync(Pin(), Radius(50));
        _flow.OpenRadiusPanel();
        _flow.HandleDropChanged();
        await AssertStepAsync(AnchorPanelStep.Adjust);
    }

    [Test]
    public async Task A_Closed_Panel_Stays_Closed_When_The_Radius_Of_Its_Pin_Is_Cleared_Again()
    {
        await FirstArmAsync();
        _flow.Close();

        await ReceiveAsync(Radius(50));
        await ReceiveAsync(NoRadius);

        await AssertStepAsync(null);
    }

    [Test]
    public async Task A_New_Drop_Asks_For_Its_Radius_Also_Where_The_Panel_Was_Closed_Before()
    {
        await FirstArmAsync();
        _flow.Close();
        await ReceiveAsync(NoAnchor);
        await OpenDropPanelAsync();
        await _flow.DropAsync();
        _flow.Close();

        await ReceiveAsync(Pin());

        await AssertStepAsync(AnchorPanelStep.FirstArm);
    }

    [Test]
    public async Task A_Radius_Refused_After_Its_Move_Is_Set_By_A_Second_Try()
    {
        await FirstArmAsync();
        _server.Answers[AnchorCommand.SetRadius] = Refused;
        Drag();
        await SetAsync();

        // The move has arrived: the pin is another one, but ours.
        await ReceiveAsync(Moved);
        _server.Answers.Clear();
        await SetAsync();

        await AssertSentAsync("move 47.0005 8", "radius 75", "radius 75");
        await AssertStepAsync(null);
        await AssertToldAsync(new AnchorNotice.Moved(),
            new AnchorNotice.Failed(AnchorCommand.SetRadius, Refused, IsAnchorMoved: true));
    }

    [Test]
    public async Task A_Move_Without_An_Answer_That_Arrives_Is_Ours()
    {
        await FirstArmAsync();
        _server.Answers[AnchorCommand.Move] = NoAnswer;
        Drag();
        await SetAsync();

        await ReceiveAsync(Moved);
        await SetAsync();

        // Dragged to where the anchor now is, there is nothing left to move.
        await AssertSentAsync("move 47.0005 8", "radius 75");
        await AssertStepAsync(null);
        await AssertToldAsync(new AnchorNotice.Failed(AnchorCommand.Move, NoAnswer));
    }

    [Test]
    public async Task A_Move_Without_An_Answer_Is_Ours_Also_In_The_Panel_After_An_Edit()
    {
        await FirstArmAsync();
        _server.Answers[AnchorCommand.Move] = NoAnswer;
        Drag();
        await SetAsync();
        _flow.Suspend();
        await ReceiveAsync();
        await AssertStepAsync(AnchorPanelStep.FirstArm);

        await ReceiveAsync(Moved);
        await SetAsync();

        await AssertSentAsync("move 47.0005 8", "radius 75");
        await AssertToldAsync(new AnchorNotice.Failed(AnchorCommand.Move, NoAnswer));
    }

    [Test]
    public async Task A_Late_Move_Does_Not_Arm_An_Anchor_Dropped_Elsewhere_Meanwhile()
    {
        await FirstArmAsync();
        var answer = _server.Hold(AnchorCommand.Move, isCancellable: false);
        Drag();
        var setting = SetAsync();
        await ReceiveAsync(NoAnchor);
        await AssertStepAsync(null);
        await ReceiveAsync(Other);
        await AssertStepAsync(AnchorPanelStep.FirstArm);

        answer.SetResult(ApiResult.Ok);
        await setting;

        await AssertSentAsync("move 47.0005 8");
        await AssertStepAsync(AnchorPanelStep.FirstArm);
    }

    [Test]
    public async Task Where_We_Moved_An_Anchor_That_Is_Gone_Is_Elsewhere_For_The_Next_One()
    {
        await FirstArmAsync();
        _server.Answers[AnchorCommand.Move] = NoAnswer;
        Drag();
        await SetAsync();
        await ReceiveAsync(NoAnchor);
        await ReceiveAsync(Other);

        await ReceiveAsync(Moved);
        await SetAsync();

        await AssertToldAsync(new AnchorNotice.Failed(AnchorCommand.Move, NoAnswer), new AnchorNotice.AnchorGone(),
            Elsewhere(AnchorSuperseded.MovedElsewhere));
        await AssertSentAsync("move 47.0005 8");
    }

    [Test]
    public async Task An_Anchor_Moved_Elsewhere_Is_Neither_Moved_Nor_Armed()
    {
        await FirstArmAsync();
        Drag();

        await ReceiveAsync(Other);
        await SetAsync();

        await AssertToldAsync(Elsewhere(AnchorSuperseded.MovedElsewhere));
        await AssertSentAsync();
        await AssertStepAsync(null);
        await Assert.That(_chart.HasHandle).IsFalse();
        // The anchor still has no radius.
        await ReceiveAsync();
        await AssertStepAsync(AnchorPanelStep.FirstArm);
    }

    [Test]
    public async Task An_Anchor_Armed_Elsewhere_During_Our_Move_Keeps_That_Radius()
    {
        await FirstArmAsync();
        var answer = _server.Hold(AnchorCommand.Move);
        Drag();
        var setting = SetAsync();
        await ReceiveAsync(Radius(40));

        answer.SetResult(ApiResult.Ok);
        await setting;

        await AssertToldAsync(new AnchorNotice.Moved(), Elsewhere(AnchorSuperseded.SetElsewhere, isAnchorMoved: true));
        await AssertSentAsync("move 47.0005 8");
        await AssertStepAsync(null);
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task A_Watch_That_Ended_Elsewhere_During_Our_Move_Gets_No_Radius(bool isRaised, bool isEditOpen)
    {
        await AdjustAsync();
        var answer = _server.Hold(AnchorCommand.Move);
        Drag();
        var setting = SetAsync();
        if (isEditOpen) OpenEdit();
        await ReceiveAsync(isRaised ? NoAnchor : NoRadius);

        if (!isRaised) answer.SetResult(ApiResult.Ok);
        await setting;

        await AssertSentAsync("move 47.0005 8");
        await AssertToldAsync(isRaised
            ? [new AnchorNotice.AnchorGone()]
            : [new AnchorNotice.Moved(), Elsewhere(AnchorSuperseded.ClearedElsewhere, isAnchorMoved: true)]);
        await AssertStepAsync(null);
        EndEdit();
        await ReceiveAsync();
        // An anchor that is still down has no radius.
        await AssertStepAsync(isRaised ? null : AnchorPanelStep.FirstArm);
    }

    public static IEnumerable<(string, Action<AnchorWatchFlow>)> WaysOutOfAMove() =>
    [
        ("Moving", flow => flow.SetMoving(false)),
        ("Close", flow => flow.Close()),
        ("Adjust", flow => flow.OpenRadiusPanel()),
        ("Edit", flow => flow.Suspend()),
    ];

    [Test]
    [MethodDataSource(nameof(WaysOutOfAMove))]
    public async Task A_Drag_That_Is_Given_Up_Puts_The_Pin_Back(string wayOut, Action<AnchorWatchFlow> leave)
    {
        await AdjustAsync();
        Drag();

        leave(_flow);

        await Assert.That((_flow.IsMoving, _chart.HasHandle, _chart.Lat)).IsEqualTo((false, false, PinLat)).Because(wayOut);
        await AssertSentAsync();
    }

    [Test]
    public async Task Adjust_During_A_Move_Drops_The_Drag_And_Sets_The_Radius_Alone()
    {
        await AdjustAsync();
        Drag();

        _flow.OpenRadiusPanel();
        await SetAsync();

        await AssertSentAsync("radius 75");
    }

    // --- Before the chart ---

    [Test]
    public async Task A_Raise_That_Is_Answered_After_Its_Anchor_Went_Is_Through()
    {
        await ReceiveAsync(Pin(), Radius(50));
        var answer = _server.Hold(AnchorCommand.Raise);
        var raising = _flow.ToggleAsync();
        await ReceiveAsync(NoAnchor);

        answer.SetResult(ApiResult.Ok);
        await raising;

        await AssertToldAsync(new AnchorNotice.Raised());
        await Assert.That(_flow.IsRaisePending).IsFalse();
    }

    // The client applies what it hears before it tells the page.
    [Test]
    public async Task A_Drag_Given_Up_Right_After_The_Anchor_Went_Puts_No_Pin_Anywhere()
    {
        await AdjustAsync();
        Drag();
        NoAnchor(_client.Data);

        _flow.Close();

        await Assert.That((_flow.IsMoving, _chart.HasHandle, _chart.Lat)).IsEqualTo((false, false, MovedLat));
    }

    [Test]
    public async Task A_Radius_Tapped_Right_After_The_Anchor_Went_Is_Not_Sent()
    {
        await AdjustAsync();
        NoAnchor(_client.Data);

        await SetAsync();

        await AssertSentAsync();
        await AssertToldAsync(Elsewhere(AnchorSuperseded.RaisedElsewhere));
    }

    [Test]
    public async Task A_Panel_Asked_For_Right_After_The_Anchor_Went_Follows_The_Next_One_Without_A_Warning()
    {
        await ReceiveAsync(Pin(), Radius(50));
        NoAnchor(_client.Data);
        _flow.OpenRadiusPanel();

        await ReceiveAsync(Other, Radius(60));

        await Assert.That(_flow.Panel?.RadiusMeters).IsEqualTo(60);
        await AssertToldAsync();
    }

    [Test]
    public async Task A_Message_Before_The_Chart_Is_Up_Is_Followed_Without_A_Drawing()
    {
        var flow = NewFlow();
        flow.OpenRadiusPanel();

        flow.FollowMessage();

        await Assert.That(flow.Panel).IsNull();
        await AssertToldAsync(new AnchorNotice.AnchorGone());
    }

    [Test]
    public async Task Before_The_Chart_Is_Up_Nothing_Is_Moved_Or_Previewed()
    {
        await ReceiveAsync(Pin(), Radius(50));
        var flow = NewFlow();
        flow.OpenRadiusPanel();

        flow.SetMoving(true);
        flow.PreviewRadius(75);
        flow.FollowMessage();

        await Assert.That((flow.IsMoving, flow.PendingPin)).IsEqualTo((false, null));
        await Assert.That(_chart.Radius).IsEqualTo(50);
    }

    [Test]
    public async Task A_Pin_Dragged_Just_The_Least_Distance_Is_Moved()
    {
        // Half a metre to the bit.
        const double halfMetre = 4.496608029593653e-06;
        await Assert.That(GeoMath.HaversineMeters(0, 8, halfMetre, 8)).IsEqualTo(0.5);
        await ReceiveAsync(Pin(0), Radius(50));
        _flow.OpenRadiusPanel();
        Drag(halfMetre);

        await SetAsync();

        await Assert.That(_server.Requests[0]).StartsWith("move ");
    }

    [Test]
    public async Task Closing_The_Panel_Of_An_Armed_Anchor_Keeps_No_Reminder_Of_Its_Radius_Away()
    {
        await AdjustAsync();
        _flow.Close();

        await ReceiveAsync(NoRadius);

        await AssertStepAsync(AnchorPanelStep.FirstArm);
    }
}
