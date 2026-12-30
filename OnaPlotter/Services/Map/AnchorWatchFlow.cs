using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The anchor watch as the helm runs it from the chart: raise, drop, first
/// radius, adjust and move. It owns which <see cref="AnchorPanel"/> is open,
/// the order of the writes to the server, and what a change from elsewhere
/// does to an open panel. The drop itself, which outlives the page, is
/// <see cref="AnchorDropFlow"/>'s; the drawing is
/// <see cref="ServerAnchorController"/>'s.
/// <para>A command belongs to the panel it was given in. The panel can be
/// closed or replaced while the command is out: <see cref="IsBusy"/> stays, so
/// the new panel can't send a second one, and the late answer leaves the new
/// panel alone.</para>
/// <para>One per visit of the Map page, on its thread.</para>
/// </summary>
public sealed class AnchorWatchFlow
{
    /// <summary>A pin dragged by less has not moved: far below the scatter of a
    /// fix and any sane radius.</summary>
    private const double MinMoveMeters = 0.5;

    /// <summary>How long the anchor may stay after its raise before the helm is
    /// told that it is still there.</summary>
    private static readonly TimeSpan RaiseTimeout = TimeSpan.FromSeconds(5);

    private readonly IAnchorAlarmApi _api;
    private readonly ISignalkClient _client;
    private readonly AnchorDropFlow _drop;
    private readonly StopNavigationFlow _stop;
    private readonly IToastService _toasts;
    private readonly TimeProvider _time;
    private readonly Action<AnchorNotice> _notify;
    private readonly Func<Task> _render;
    private readonly Func<bool> _isOtherEditOpen;
    private readonly AnchorPanelReopenPolicy _reopen = new();
    private IMapLayerSource? _chart;
    private ServerAnchorController? _drawing;

    // Whether our last radius was set on Auto: while it is the anchor's, the
    // next panel starts there again, not on the number nearest to it.
    private bool _wasSetOnAuto;
    // The radius our last Set sent, also without an answer, and the server's
    // right before. The first change uses it up, be it the echo or not: a Set
    // that was lost has none.
    private (double Sent, double? Before)? _awaitedEcho;
    // Since when a raise waits for its anchor to go; null while none does.
    private DateTime? _raisePendingUtc;
    // The helm was told that a raise got no answer, and is to hear when the
    // anchor goes.
    private bool _isRaiseUnanswered;
    // The anchor went since the last raise was sent. One that is down when the
    // answer comes is a new one.
    private bool _hasAnchorGone;
    // Where our moves put the anchor that is down, or may have: also those that
    // are out or got no answer. Its position there is no news from elsewhere,
    // however late it comes and whichever panel is open by then.
    private readonly List<(double Lat, double Lon)> _ownMoves = [];
    // Stops the Set that is out.
    private CancellationTokenSource? _set;

    /// <param name="notify">Tells the helm.</param>
    /// <param name="render">Shows the page's state now, in the middle of a
    /// step.</param>
    /// <param name="isOtherEditOpen">Whether an edit has the panel's place right
    /// now.</param>
    public AnchorWatchFlow(IAnchorAlarmApi api, ISignalkClient client, AnchorDropFlow drop, StopNavigationFlow stop,
        IToastService toasts, TimeProvider time, Action<AnchorNotice> notify, Func<Task> render,
        Func<bool> isOtherEditOpen)
    {
        _api = api;
        _client = client;
        _drop = drop;
        _stop = stop;
        _toasts = toasts;
        _time = time;
        _notify = notify;
        _render = render;
        _isOtherEditOpen = isOtherEditOpen;
    }

    private NavigationData Data => _client.Data;

    /// <summary>The open panel; null while none is.</summary>
    public AnchorPanel? Panel { get; private set; }

    /// <summary>A drop, move or radius is out, also when its panel is
    /// gone.</summary>
    public bool IsBusy { get; private set; }

    /// <summary>The helm can drag the pin. The server hears of it with the
    /// radius.</summary>
    public bool IsMoving { get; private set; }

    /// <summary>Where Set would move the anchor to; null when it stays where the
    /// server has it. Looking at it does not end the drag.</summary>
    public (double Lat, double Lon)? PendingPin =>
        IsMoving && _chart is not null ? MovedTo(_chart.Layers.Anchor.AnchorDragPosition) : null;

    // Written so that a position that is no number is no move either.
    private (double Lat, double Lon)? MovedTo(AnchorLatLng? dragged) =>
        dragged is { } to && ServerPin is { } pin
            && GeoMath.HaversineMeters(pin.Lat, pin.Lon, to.Lat, to.Lon) >= MinMoveMeters
            ? (to.Lat, to.Lon) : null;

    /// <summary>A raise is out: the anchor stays "active" until the server's
    /// change is here.</summary>
    public bool IsRaising { get; private set; }

    /// <summary>The anchor is on its way up: from the tap until it is gone, the
    /// raise is refused, or it was waited for too long.</summary>
    public bool IsRaisePending => _raisePendingUtc is not null;

    /// <summary>The anchor looks "active", but no write may follow its raise: it
    /// could bring the anchor or its radius back.</summary>
    private bool IsRaiseUnsettled => IsRaising || IsRaisePending;

    private bool IsRadiusPanelOpen => Panel is { Step: not AnchorPanelStep.Drop };

    /// <summary>The chart is up. Before that nothing can be raised, dropped or
    /// moved.</summary>
    public void Attach(IMapLayerSource chart, ServerAnchorController drawing)
    {
        _chart = chart;
        _drawing = drawing;
    }

    /// <summary>The Anchor button, confirmed: raises the anchor that is down,
    /// else opens the panel to drop one.</summary>
    public async Task ToggleAsync()
    {
        if (_chart is null || IsRaising) return;
        if (Data.AnchorActive)
        {
            await RaiseAsync();
        }
        else if (_drop.Pending)
        {
            // A second drop is not what this tap means, the radius is what is
            // left to do. Opened anew when it is open already: from here it
            // can be closed.
            _notify(new AnchorNotice.DropPending());
            OpenRadiusPanel();
        }
        else if (_drop.RequestInFlight)
        {
            _notify(new AnchorNotice.DropInProgress());
        }
        else if (!HasLiveFix)
        {
            _notify(new AnchorNotice.NoFix());
        }
        else
        {
            // A drag still open on the chart goes with the panel it belonged to.
            CancelMove();
            Panel = new() { Step = AnchorPanelStep.Drop, IsAutoPicked = _wasSetOnAuto };
        }
    }

    // The server drops at its last position, however old that is.
    private bool HasLiveFix => Data.Latitude is not null && Data.Longitude is not null && !Data.IsPositionStale;

    // A raise never waits for a Set that is out, which can hang until its
    // timeout: it stops it. The stopped request is gone, or reached the server
    // first.
    private async Task RaiseAsync()
    {
        IsRaising = true;
        _hasAnchorGone = false;
        bool isSetStopped = _set is not null;
        _set?.Cancel();
        try
        {
            // Before the request: the helm sees the tap taken while a slow
            // server answers.
            AwaitRaise();
            var result = await ApiResult.Try(() => _api.RaiseAsync());

            if (result.Success || result.IsOutcomeUnknown)
            {
                bool isAnchorLeft = Data.AnchorActive && !_hasAnchorGone;
                if (isAnchorLeft) AwaitRaise();
                _isRaiseUnanswered = !result.Success && isAnchorLeft;
                _notify(_isRaiseUnanswered ? new AnchorNotice.RaiseUnanswered(isSetStopped) : new AnchorNotice.Raised());
                return;
            }
            // An earlier raise without an answer can still take the anchor.
            if (!_isRaiseUnanswered)
            {
                _raisePendingUtc = null;
                ShowRaising(false);
            }
            bool isAnchorGone = !Data.AnchorActive;
            _notify(new AnchorNotice.Failed(AnchorCommand.Raise, result, IsSetStopped: isSetStopped,
                IsAnchorGone: isAnchorGone, IsAnchorReplaced: !isAnchorGone && _hasAnchorGone));
            // Here, or the next message would say it again.
            if (isAnchorGone) CloseRadiusPanelWithoutAnchor();
        }
        finally
        {
            IsRaising = false;
        }
    }

    // Dims the anchor and waits for it to go. The wait counts from here: again
    // from the answer, which can take longer than it.
    private void AwaitRaise()
    {
        _raisePendingUtc = UtcNow();
        ShowRaising(true);
    }

    private void ShowRaising(bool isRaising)
    {
        if (_chart is { } chart) Draw(() => chart.Layers.Anchor.SetAnchorRaising(isRaising), "Show anchor raising");
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    /// <summary>The link went or came back. The wait for a raise starts anew:
    /// what became of the anchor can only be heard from then on, and not with
    /// the first message.</summary>
    public void HandleConnectionChanged()
    {
        if (IsRaisePending) _raisePendingUtc = UtcNow();
    }

    // The raise is through once the anchor is gone. One that is still there after
    // the wait is not to look raised.
    private void SettleRaise()
    {
        if (_raisePendingUtc is not { } since) return;
        if (Data.AnchorActive)
        {
            // While the link is down nobody knows: the anchor can be gone.
            if (!_client.IsConnected || UtcNow() - since <= RaiseTimeout) return;
            ShowRaising(false);
            _notify(new AnchorNotice.RaiseNotConfirmed());
        }
        _raisePendingUtc = null;
    }

    /// <summary>Opens the panel to set or change the radius. A move that is
    /// open is cancelled: its handle and drag would stay on the chart with
    /// nothing left to commit or revert them.</summary>
    public void OpenRadiusPanel()
    {
        CancelMove();
        bool isFirstArm = Data.AnchorIncomplete || _drop.Pending;
        Panel = new()
        {
            Step = isFirstArm ? AnchorPanelStep.FirstArm : AnchorPanelStep.Adjust,
            RadiusMeters = ServerRadius,
            // Not on Auto when another plotter has set a radius since: Set, be it
            // only to move the pin, would put that back to Auto's.
            IsAutoPicked = _wasSetOnAuto && (isFirstArm || _drop.IsOwnRadiusActive || _awaitedEcho is not null),
            CanClose = true,
            Pin = isFirstArm ? ServerPin : null,
            KnownRadiusMeters = Data.AnchorMaxRadius,
        };
    }

    private double? ServerRadius => Data.AnchorMaxRadius is double r and > 0 ? r : null;

    private (double Lat, double Lon)? ServerPin =>
        Data.AnchorLatitude is double lat && Data.AnchorLongitude is double lon ? (lat, lon) : null;

    /// <summary>Drop: sends it, turns the panel into the radius step, and stops
    /// the active course.</summary>
    public async Task DropAsync()
    {
        // A fast second tap comes before the panel shows it is busy.
        if (IsBusy || Panel is not { } panel) return;
        // Not seen by the data tick yet, which does the same.
        if (Data.AnchorActive)
        {
            if (Data.AnchorIncomplete)
            {
                OpenRadiusPanel();
                return;
            }
            Panel = null;
            _notify(new AnchorNotice.DroppedElsewhere());
            return;
        }
        if (!HasLiveFix)
        {
            _notify(new AnchorNotice.NoFix());
            return;
        }
        IsBusy = true;
        _reopen.ForgetDismissal();
        try
        {
            if (!await SendDropAsync(panel)) return;
        }
        finally
        {
            IsBusy = false;
        }

        // After the drop: stopped first, a drop that fails would leave the boat
        // with neither course nor anchor. The radius doesn't wait for it: the
        // alarm comes first.
        if (!Data.HasActiveCourse) return;
        await _render();
        var stop = await _stop.RequestStopAsync();
        if (stop.Outcome == StopNavigationOutcome.Failed)
            _notify(new AnchorNotice.CourseNotStopped(stop.ErrorMessage));
    }

    // Whether the anchor is down.
    private async Task<bool> SendDropAsync(AnchorPanel panel)
    {
        if (await _drop.DropAsync() is not { } drop)
        {
            _notify(new AnchorNotice.DropInProgress());
            return false;
        }
        if (drop.Outcome == AnchorDropOutcome.Unconfirmed)
        {
            // The drop flow says so when its position never comes, and the data
            // tick opens the radius when it does. The course stays: by then it
            // may be another one.
            _notify(Data.AnchorActive
                ? new AnchorNotice.DroppedElsewhere(Data.HasActiveCourse)
                : new AnchorNotice.DropUnanswered(Data.HasActiveCourse));
            if (Panel == panel) Panel = null;
            return false;
        }
        if (drop.Outcome == AnchorDropOutcome.NotDropped)
        {
            _notify(new AnchorNotice.Failed(AnchorCommand.Drop, drop.Result));
            return false;
        }
        // Armed already, from a page opened since, there is no step 2.
        _notify(new AnchorNotice.Dropped(_drop.IsOwnRadiusActive));
        // Its panel closed or replaced meanwhile: the reminder brings the radius
        // panel back.
        if (Panel == panel)
        {
            panel.Step = AnchorPanelStep.FirstArm;
            panel.RadiusMeters = null;
            panel.IsAutoPicked = true;
            panel.Pin = ServerPin;
        }
        return true;
    }

    /// <summary>Shows a radius on the chart's ring without sending it, until the
    /// panel closes.</summary>
    public void PreviewRadius(double meters)
    {
        // A tap that lands while the panel closes would start a preview that no
        // panel ends.
        if (_drawing is null || !IsRadiusPanelOpen) return;
        Draw(() => _drawing.PreviewRadius(meters), "Preview anchor radius");
    }

    /// <summary>Lets the helm drag the pin, or ends that and puts it
    /// back.</summary>
    public void SetMoving(bool enable)
    {
        if (IsBusy || _chart is null) return;
        if (!enable)
        {
            CancelMove();
            return;
        }
        // A tap that lands while the panel closes would show a handle that no
        // panel takes away.
        if (!IsRadiusPanelOpen) return;
        IsMoving = true;
        Draw(() => _chart.Layers.Anchor.SetAnchorMoveMode(true), "Enable anchor move");
    }

    // Ends a move without sending it: the pin goes back to the server's
    // position.
    private void CancelMove()
    {
        if (!IsMoving) return;
        IsMoving = false;
        // A move starts with the chart up only.
        var anchor = _chart!;
        Draw(() =>
        {
            anchor.Layers.Anchor.SetAnchorMoveMode(false);
            if (ServerPin is { } pin) anchor.Layers.Anchor.SetAnchorPosition(pin.Lat, pin.Lon);
        }, "Cancel anchor move");
    }

    /// <summary>Set: sends a dragged pin and then the radius, and closes the
    /// panel. No radius follows a move that failed, and neither is sent once a
    /// raise is, or when the anchor is gone or no longer the one the panel opened
    /// for.</summary>
    /// <param name="meters">The radius.</param>
    /// <param name="isAuto">Whether Auto was picked.</param>
    public async Task SetRadiusAsync(double meters, bool isAuto)
    {
        if (IsBusy || Panel is not { } panel) return;
        if (IsRaiseUnsettled)
        {
            _notify(new AnchorNotice.RaiseInProgress());
            return;
        }
        IsBusy = true;
        using var set = new CancellationTokenSource();
        _set = set;
        try
        {
            if (Superseded(panel) is { } before)
            {
                GiveUp(panel, new(before));
                return;
            }

            var move = IsMoving ? await SendMoveAsync(set.Token) : MoveOutcome.None;
            if (move == MoveOutcome.Failed || set.IsCancellationRequested) return;
            bool isMoved = move == MoveOutcome.Moved;

            if (Superseded(panel) is { } between)
            {
                GiveUp(panel, new(between, isMoved));
                return;
            }

            double? radiusBefore = Data.AnchorMaxRadius;
            var result = await ApiResult.Try(() => _api.SetMaxRadiusAsync(meters, set.Token));

            // From here there is nothing left to stop.
            _set = null;
            // Also without an answer: the server may have it, and what comes
            // over the stream then is ours. Without an anchor nothing comes, and
            // the next one's radius is not ours.
            if ((result.Success || result.IsOutcomeUnknown) && (Data.AnchorActive || _drop.Pending))
            {
                _drop.OwnRadius = meters;
                _awaitedEcho = (meters, radiusBefore);
                _wasSetOnAuto = isAuto;
            }
            if (!result.Success)
            {
                // What stopped it has the word.
                if (!set.IsCancellationRequested)
                    _notify(new AnchorNotice.Failed(AnchorCommand.SetRadius, result, isMoved));
                return;
            }
            // A panel opened since closes with the echo.
            if (Panel != panel) return;
            EndPreview();
            Panel = null;
        }
        finally
        {
            _set = null;
            IsBusy = false;
        }
    }

    private enum MoveOutcome { None, Moved, Failed }

    // Sends the dragged position. After a failure the drag stays, to try again.
    private async Task<MoveOutcome> SendMoveAsync(CancellationToken ct)
    {
        var chart = _chart!;
        AnchorLatLng? dragged;
        try { dragged = chart.Layers.Anchor.GetAnchorMovedLatLng(); }
        catch (Exception ex) { _toasts.LogException(ex, "Read moved anchor position"); return MoveOutcome.Failed; }

        if (MovedTo(dragged) is not { } to)
        {
            EndMove(chart);
            return MoveOutcome.None;
        }

        _ownMoves.Add(to);
        var result = await ApiResult.Try(() => _api.SetPositionAsync(to.Lat, to.Lon, ct));

        if (!result.Success)
        {
            if (!ct.IsCancellationRequested) _notify(new AnchorNotice.Failed(AnchorCommand.Move, result));
            if (!result.IsOutcomeUnknown) _ownMoves.Remove(to);
            return MoveOutcome.Failed;
        }

        _notify(new AnchorNotice.Moved());
        EndMove(chart);
        // A server that answers with the position it already had changes
        // nothing the drawing would see: the pin goes to the server's position
        // with the next sync in any case, also until the echo is here.
        _drawing!.InvalidateDrawn();
        return MoveOutcome.Moved;
    }

    private void EndMove(IMapLayerSource chart)
    {
        IsMoving = false;
        Draw(() => chart.Layers.Anchor.SetAnchorMoveMode(false), "Clear anchor move handle");
    }

    // Ends a Set whose anchor is another one now, or not to be set any more.
    private void GiveUp(AnchorPanel panel, AnchorNotice.Superseded notice)
    {
        if (Panel == panel)
        {
            CloseWith(notice);
            // An anchor left without a radius asks for one again.
            _reopen.Rearm();
        }
        else _notify(notice);
    }

    // Why a panel's radius is no longer for the anchor it opened for. While our
    // drop is on its way the server has the anchor already, so a first radius
    // may follow at once, unless one arrived that is not ours. An armed anchor
    // may have moved, but a radius sent after its watch ended would be left on
    // the server, or arm an anchor that has none.
    private AnchorSuperseded? Superseded(AnchorPanel panel)
    {
        if (panel.Step != AnchorPanelStep.FirstArm)
        {
            if (!Data.AnchorActive) return AnchorSuperseded.RaisedElsewhere;
            return Data.AnchorIncomplete ? AnchorSuperseded.ClearedElsewhere : null;
        }
        if (_drop.Pending)
            return Data.AnchorMaxRadius is null || _drop.IsOwnRadiusActive ? null : AnchorSuperseded.SetElsewhere;
        return AnchorFirstArmGuard.Superseded(Data, panel.Pin, _ownMoves);
    }

    /// <summary>Close: the helm wants neither to drop nor to set.</summary>
    public void Close()
    {
        // The panel does not come back for this pin. Closed before the dropped
        // pin is here there is none to remember: it comes back with the pin, as
        // a reminder of the radius.
        if (IsRadiusPanelOpen && Data.AnchorIncomplete)
        {
            // An anchor without a radius is down, and so has a pin.
            var (lat, lon) = ServerPin!.Value;
            _reopen.MarkDismissed(lat, lon);
        }
        CloseWith(null);
    }

    /// <summary>Another edit takes the place of the panel. No dismissal: for an
    /// anchor without a radius the panel comes back when the edit ends.</summary>
    public void Suspend()
    {
        if (Panel is null) return;
        bool isDueAgain = IsRadiusPanelOpen && Data.AnchorIncomplete;
        CloseWith(null);
        if (isDueAgain) _reopen.Rearm();
    }

    private void CloseWith(AnchorNotice? notice)
    {
        Panel = null;
        CancelMove();
        EndPreview();
        if (notice is not null) _notify(notice);
    }

    /// <summary>What a message of the server means at once: whether a raise is
    /// through or waited for too long, and that the radius panel closes when no
    /// anchor is down and none on its way. Not left to the data tick: a new
    /// anchor can be here before it, and a step of it that fails or waits would
    /// keep the raise unsettled, and Set refused. Also on a timer, for a
    /// silent link.</summary>
    public void FollowMessage()
    {
        // Before the raise is settled below.
        bool isOurs = IsRaiseUnsettled || _isRaiseUnanswered;
        if (_isRaiseUnanswered && !Data.AnchorActive)
        {
            _isRaiseUnanswered = false;
            _notify(new AnchorNotice.Raised());
        }
        SettleRaise();
        // The helm knows by now that the anchor is still there.
        if (!IsRaiseUnsettled) _isRaiseUnanswered = false;
        // The pin of our drop comes after its answer, which opened the panel.
        if (Data.AnchorActive && Panel is { Step: AnchorPanelStep.FirstArm, Pin: null } panel) panel.Pin = ServerPin;
        if (Data.AnchorActive || _drop.Pending) return;
        _ownMoves.Clear();
        _hasAnchorGone = true;
        _drawing?.FollowAnchorGone();
        // A Set that is out is stopped: its anchor is gone, and the radius would
        // go to the next one.
        if (!isOurs && (IsRadiusPanelOpen || _set is not null)) _notify(new AnchorNotice.AnchorGone());
        _set?.Cancel();
        CloseRadiusPanelWithoutAnchor();
    }

    /// <summary>The drop's state changed. Closes the radius panel when the
    /// anchor never came, which the drop flow tells the helm itself.</summary>
    public void HandleDropChanged()
    {
        if (!Data.AnchorActive && !_drop.InProgress) CloseRadiusPanelWithoutAnchor();
    }

    // The drawing takes the handle and the drag away with the anchor. A preview
    // held for a pin that was not drawn yet would show with the next one.
    private void CloseRadiusPanelWithoutAnchor()
    {
        if (!IsRadiusPanelOpen) return;
        Panel = null;
        IsMoving = false;
        EndPreview();
    }

    /// <summary>What the server's anchor of this data tick means for the panel:
    /// closes one it overtook, says what changed under an open one, and opens
    /// the radius for an anchor without one. After the drawing followed.</summary>
    public async Task FollowServerAsync()
    {
        // A command that is out settles its panel itself, and a raise ends it.
        if (!IsBusy && !IsRaiseUnsettled && Data.AnchorActive && Panel is { } panel) await FollowInPanelAsync(panel);
        // Also right after that closed it.
        if (Panel is null && Data.AnchorMaxRadius != _awaitedEcho?.Before) _awaitedEcho = null;

        // Once per anchor seen, so that step 2 isn't lost with the panel. While
        // our own drop is out it waits: its answer switches the panel.
        if (_reopen.ShouldReopen(Data.AnchorIncomplete, ServerPin,
                panelOpen: IsRadiusPanelOpen, otherEditOpen: _isOtherEditOpen() || _drop.RequestInFlight,
                raiseInFlight: IsRaiseUnsettled))
        {
            OpenRadiusPanel();
            await _render();
        }
    }

    private async Task FollowInPanelAsync(AnchorPanel panel)
    {
        switch (panel.Step)
        {
            // A Set would overwrite the radius that is there now. It is our own
            // when the Set's panel was replaced meanwhile.
            case AnchorPanelStep.FirstArm when !Data.AnchorIncomplete:
                CloseWith(_drop.IsOwnRadiusActive
                    ? null : new AnchorNotice.Superseded(AnchorSuperseded.SetElsewhere));
                await _render();
                break;

            // A drop would take the place of that anchor.
            case AnchorPanelStep.Drop when !Data.AnchorIncomplete && !_drop.InProgress:
                Panel = null;
                _notify(new AnchorNotice.DroppedElsewhere());
                await _render();
                break;

            // Dropped again or cleared: a Set would arm the new pin with a pick
            // that the chart no longer shows.
            case AnchorPanelStep.Adjust when Data.AnchorIncomplete:
                CloseWith(new AnchorNotice.Superseded(AnchorSuperseded.ClearedElsewhere));
                await _render();
                break;

            // The panel follows, unless the helm picked a radius; what
            // changed is said either way.
            case AnchorPanelStep.Adjust when panel.RadiusMeters != ServerRadius:
                panel.RadiusMeters = ServerRadius;
                // The arm above took the anchor without a radius.
                double now = Data.AnchorMaxRadius!.Value;
                if (panel.KnownRadiusMeters is double known && !AnchorIdentity.IsSameRadius(now, known))
                {
                    panel.KnownRadiusMeters = now;
                    // Only the first change after our Set is its echo; a later one
                    // came from elsewhere, even back to our value.
                    bool isOurs = _awaitedEcho is { } echo && AnchorIdentity.IsSameRadius(echo.Sent, now);
                    _awaitedEcho = null;
                    if (!isOurs)
                    {
                        panel.IsAutoPicked = false;
                        _notify(new AnchorNotice.RadiusChanged(now));
                    }
                }
                await _render();
                break;
        }
    }

    // The ring shows the server's radius again, also when that never changed.
    private void EndPreview()
    {
        if (_drawing is { } drawing) Draw(() => drawing.EndPreview(Data), "End anchor preview");
    }

    // A chart that fails holds up no command.
    private void Draw(Action draw, string what)
    {
        try { draw(); }
        catch (Exception ex) { _toasts.LogException(ex, what); }
    }
}
