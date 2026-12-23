using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Settings;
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
    public const double MinMoveMeters = 0.5;

    /// <summary>Radii closer than this are the same one.</summary>
    private const double SameRadiusMeters = 0.5;

    private readonly IAnchorAlarmApi _api;
    private readonly ISignalkClient _client;
    private readonly AnchorDropFlow _drop;
    private readonly StopNavigationFlow _stop;
    private readonly IAlarmThresholds _settings;
    private readonly IToastService _toasts;
    private readonly Action<AnchorNotice> _notify;
    private readonly Func<Task> _render;
    private readonly Func<bool> _isOtherEditOpen;
    private readonly AnchorPanelReopenPolicy _reopen = new();
    private IMapAnchorJs? _chart;
    private ServerAnchorController? _drawing;

    // Whether the last radius was set on Auto: the next panel starts there
    // again, not on the number nearest to it.
    private bool _wasSetOnAuto;
    // The radius our last Set sent, also without an answer, until its echo.
    // The first change an open Adjust panel sees uses it up, or the echo while
    // no panel is open.
    private double? _awaitedEcho;

    /// <param name="notify">Tells the helm.</param>
    /// <param name="render">Shows the page's state now, in the middle of a
    /// step.</param>
    /// <param name="isOtherEditOpen">Whether an edit has the panel's place right
    /// now.</param>
    public AnchorWatchFlow(IAnchorAlarmApi api, ISignalkClient client, AnchorDropFlow drop, StopNavigationFlow stop,
        IAlarmThresholds settings, IToastService toasts, Action<AnchorNotice> notify, Func<Task> render,
        Func<bool> isOtherEditOpen)
    {
        _api = api;
        _client = client;
        _drop = drop;
        _stop = stop;
        _settings = settings;
        _toasts = toasts;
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

    /// <summary>A raise is out: the anchor stays "active" until the server's
    /// change is here.</summary>
    public bool IsRaising { get; private set; }

    private bool IsRadiusPanelOpen => Panel is { Step: not AnchorPanelStep.Drop };

    /// <summary>The chart is up. Before that nothing can be raised, dropped or
    /// moved.</summary>
    public void Attach(IMapAnchorJs chart, ServerAnchorController drawing)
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
            await RaiseAsync(_chart);
        }
        else if (_drop.Pending)
        {
            // A second drop is not what this tap means, the radius is what is
            // left to do. Opened anew when it is open already: from here it
            // can be closed.
            _notify(new AnchorNotice.DropPending());
            await OpenRadiusPanelAsync();
        }
        else if (_drop.RequestInFlight)
        {
            _notify(new AnchorNotice.DropInProgress());
        }
        else if (!HasFix)
        {
            _notify(new AnchorNotice.NoFix());
        }
        else
        {
            // A drag still open on the chart goes with the panel it belonged to.
            await CancelMoveAsync();
            Panel = new() { Step = AnchorPanelStep.Drop, IsAutoPicked = _wasSetOnAuto };
        }
    }

    private bool HasFix => Data.Latitude is not null && Data.Longitude is not null;

    private async Task RaiseAsync(IMapAnchorJs chart)
    {
        IsRaising = true;
        try
        {
            // Before the request: the helm sees the tap taken while a slow
            // server answers.
            _drawing?.MarkRaisePending();
            await DrawAsync(() => chart.SetAnchorRaisingAsync(true), "Set anchor raising");
            ApiResult result;
            try { result = await _api.RaiseAsync(); }
            catch (Exception ex) { _toasts.LogException(ex, "Raise anchor"); return; }

            if (result.Success)
            {
                _notify(new AnchorNotice.Raised());
                return;
            }
            _drawing?.CancelRaisePending();
            await DrawAsync(() => chart.SetAnchorRaisingAsync(false), "Reset anchor raising");
            _notify(new AnchorNotice.Failed(AnchorCommand.Raise, result));
        }
        finally
        {
            IsRaising = false;
        }
    }

    /// <summary>Opens the panel to set or change the radius. A move that is
    /// open is cancelled: its handle and drag would stay on the chart with
    /// nothing left to commit or revert them.</summary>
    public async Task OpenRadiusPanelAsync()
    {
        await CancelMoveAsync();
        bool isFirstArm = Data.AnchorIncomplete || _drop.Pending;
        Panel = new()
        {
            Step = isFirstArm ? AnchorPanelStep.FirstArm : AnchorPanelStep.Adjust,
            InitialRadiusMeters = Data.AnchorMaxRadius is double r and > 0 ? (int)Math.Round(r) : null,
            IsAutoPicked = _wasSetOnAuto,
            CanClose = true,
            Pin = isFirstArm ? ServerPin : null,
            KnownRadiusMeters = Data.AnchorMaxRadius,
        };
    }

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
                await OpenRadiusPanelAsync();
                return;
            }
            Panel = null;
            _notify(new AnchorNotice.DroppedElsewhere());
            return;
        }
        if (!HasFix)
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
            panel.InitialRadiusMeters = null;
            panel.IsAutoPicked = true;
            panel.Pin = ServerPin;
        }
        return true;
    }

    /// <summary>Shows a radius on the chart's ring without sending it, until the
    /// panel closes.</summary>
    public async Task PreviewRadiusAsync(int meters)
    {
        // A tap that lands while the panel closes would start a preview that no
        // panel ends.
        if (_drawing is null || !IsRadiusPanelOpen) return;
        await DrawAsync(() => _drawing.PreviewRadiusAsync(meters), "Preview anchor radius");
    }

    /// <summary>Lets the helm drag the pin, or ends that and puts it
    /// back.</summary>
    public async Task SetMovingAsync(bool enable)
    {
        if (IsBusy || _chart is null) return;
        if (!enable)
        {
            await CancelMoveAsync();
            return;
        }
        IsMoving = true;
        await DrawAsync(() => _chart.SetAnchorMoveModeAsync(true), "Enable anchor move");
    }

    // Ends a move without sending it: the pin goes back to the server's
    // position.
    private async Task CancelMoveAsync()
    {
        if (!IsMoving) return;
        IsMoving = false;
        if (_chart is null) return;
        await DrawAsync(async () =>
        {
            await _chart.SetAnchorMoveModeAsync(false);
            if (ServerPin is { } pin) await _chart.SetAnchorPositionAsync(pin.Lat, pin.Lon);
        }, "Cancel anchor move");
    }

    /// <summary>Set: sends a dragged pin and then the radius, and closes the
    /// panel. No radius follows a move that failed, or an anchor that was armed,
    /// moved or raised elsewhere since its first radius was asked for.</summary>
    /// <param name="meters">The radius.</param>
    /// <param name="isAuto">Whether Auto was picked.</param>
    public async Task SetRadiusAsync(int meters, bool isAuto)
    {
        if (IsBusy || Panel is not { } panel) return;
        IsBusy = true;
        try
        {
            if (Superseded(panel, checkPin: true) is { } before)
            {
                if (Panel == panel) await CloseWithAsync(new AnchorNotice.Superseded(before));
                return;
            }

            var move = IsMoving ? await SendMoveAsync() : MoveOutcome.None;
            if (move == MoveOutcome.Failed) return;
            bool isMoved = move == MoveOutcome.Moved;

            // The echo of our own move may not be here yet.
            if (Superseded(panel, checkPin: !isMoved) is { } between)
            {
                if (Panel == panel) await CloseWithAsync(new AnchorNotice.Superseded(between, isMoved));
                return;
            }

            ApiResult result;
            try { result = await _api.SetMaxRadiusAsync(meters); }
            catch (Exception ex) { result = ApiResult.Fail(ex.Message); }

            // Also without an answer: the server may have it, and what comes
            // over the stream then is ours.
            if (result.Success || result.IsOutcomeUnknown) _drop.OwnRadius = _awaitedEcho = meters;
            if (!result.Success)
            {
                _notify(new AnchorNotice.Failed(AnchorCommand.SetRadius, result, isMoved));
                return;
            }
            await _settings.SetManualAnchorRadiusMetersAsync(meters);
            _wasSetOnAuto = isAuto;
            // A panel opened since closes with the echo.
            if (Panel != panel) return;
            await EndPreviewAsync();
            // Another one may have opened during that redraw.
            if (Panel == panel) Panel = null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private enum MoveOutcome { None, Moved, Failed }

    // Sends the dragged position. After a failure the drag stays, to try again.
    private async Task<MoveOutcome> SendMoveAsync()
    {
        if (_chart is null) { IsMoving = false; return MoveOutcome.None; }

        AnchorLatLng? dragged;
        try { dragged = await _chart.GetAnchorMovedLatLngAsync(); }
        catch (Exception ex) { _toasts.LogException(ex, "Read moved anchor position"); return MoveOutcome.Failed; }

        // Written so that a position that is no number is no move either.
        if (dragged is not { } to || ServerPin is not { } pin
            || !(GeoMath.HaversineMeters(pin.Lat, pin.Lon, to.Lat, to.Lon) >= MinMoveMeters))
        {
            await EndMoveAsync(_chart);
            return MoveOutcome.None;
        }

        ApiResult result;
        try { result = await _api.SetPositionAsync(to.Lat, to.Lon); }
        catch (Exception ex) { result = ApiResult.Fail(ex.Message); }

        var firstArm = Panel is { Step: AnchorPanelStep.FirstArm } open ? open : null;
        if (!result.Success)
        {
            _notify(new AnchorNotice.Failed(AnchorCommand.Move, result));
            if (result.IsOutcomeUnknown && firstArm is not null) firstArm.UnansweredMove = (to.Lat, to.Lon);
            return MoveOutcome.Failed;
        }

        _notify(new AnchorNotice.Moved());
        // So that a second try of a radius that fails now isn't read as a move
        // elsewhere.
        if (firstArm is not null) firstArm.Pin = (to.Lat, to.Lon);
        await EndMoveAsync(_chart);
        // A server that answers with the position it already had changes
        // nothing the drawing would see: the pin goes to the server's position
        // with the next sync in any case, also until the echo is here.
        _drawing?.InvalidateDrawn();
        return MoveOutcome.Moved;
    }

    private Task EndMoveAsync(IMapAnchorJs chart)
    {
        IsMoving = false;
        return DrawAsync(() => chart.SetAnchorMoveModeAsync(false), "Clear anchor move handle");
    }

    // Why a first-arm panel no longer arms the anchor it opened for. While our
    // drop is on its way the server has the anchor already, so a radius may
    // follow at once, unless one arrived that is not ours.
    private AnchorSuperseded? Superseded(AnchorPanel panel, bool checkPin)
    {
        if (panel.Step != AnchorPanelStep.FirstArm) return null;
        if (_drop.Pending)
            return Data.AnchorMaxRadius is null || _drop.IsOwnRadiusActive ? null : AnchorSuperseded.SetElsewhere;
        return AnchorFirstArmGuard.Superseded(Data, panel.Pin, checkPin, panel.UnansweredMove);
    }

    /// <summary>Close: the helm wants neither to drop nor to set.</summary>
    public async Task CloseAsync()
    {
        // The panel does not come back for this pin. Closed before the dropped
        // pin is here there is none to remember: it comes back with the pin, as
        // a reminder of the radius.
        if (IsRadiusPanelOpen && Data.AnchorIncomplete && ServerPin is { } pin) _reopen.MarkDismissed(pin.Lat, pin.Lon);
        await CloseWithAsync(null);
    }

    /// <summary>Another edit takes the place of the panel. No dismissal: for an
    /// anchor without a radius the panel comes back when the edit ends.</summary>
    public async Task SuspendAsync()
    {
        if (Panel is null) return;
        bool isDueAgain = IsRadiusPanelOpen && Data.AnchorIncomplete;
        await CloseWithAsync(null);
        if (isDueAgain) _reopen.Rearm();
    }

    private async Task CloseWithAsync(AnchorNotice? notice)
    {
        Panel = null;
        await CancelMoveAsync();
        await EndPreviewAsync();
        if (notice is not null) _notify(notice);
    }

    /// <summary>Closes the radius panel once no anchor is down and none on its
    /// way. The first thing on every data tick, before the drawing
    /// follows.</summary>
    public async Task CloseIfRaisedElsewhereAsync()
    {
        if (!Data.AnchorActive && !_drop.Pending && await CloseRadiusPanelWithoutAnchorAsync())
            _notify(new AnchorNotice.AnchorGone());
    }

    /// <summary>The drop's state changed. Closes the radius panel when the
    /// anchor never came, which the drop flow tells the helm itself.</summary>
    public async Task HandleDropChangedAsync()
    {
        if (!Data.AnchorActive && !_drop.InProgress) await CloseRadiusPanelWithoutAnchorAsync();
    }

    // The drawing takes the handle and the drag away with the anchor. A preview
    // held for a pin that was not drawn yet would show with the next one.
    private async Task<bool> CloseRadiusPanelWithoutAnchorAsync()
    {
        if (!IsRadiusPanelOpen) return false;
        Panel = null;
        IsMoving = false;
        await EndPreviewAsync();
        return true;
    }

    /// <summary>What the server's anchor of this data tick means for the panel:
    /// closes one it overtook, says what changed under an open one, and opens
    /// the radius for an anchor without one. After the drawing followed.</summary>
    public async Task FollowServerAsync()
    {
        // A command that is out settles its panel itself.
        if (!IsBusy && Data.AnchorActive && Panel is { } panel) await FollowInPanelAsync(panel);
        // Also right after that closed it.
        if (Panel is null && Data.AnchorMaxRadius is double now && IsAwaitedEcho(now)) _awaitedEcho = null;

        // Once per anchor seen, so that step 2 isn't lost with the panel. While
        // our own drop is out it waits: its answer switches the panel. An edit
        // can have started while a panel closed above.
        if (_reopen.ShouldReopen(Data.AnchorIncomplete, Data.AnchorLatitude, Data.AnchorLongitude,
                panelOpen: IsRadiusPanelOpen, otherEditOpen: _isOtherEditOpen() || _drop.RequestInFlight,
                raiseInFlight: IsRaising))
        {
            await OpenRadiusPanelAsync();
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
                await CloseWithAsync(_drop.IsOwnRadiusActive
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
                await CloseWithAsync(new AnchorNotice.RadiusCleared());
                await _render();
                break;

            // The ring keeps showing what Set would send, so say what changed.
            case AnchorPanelStep.Adjust when Data.AnchorMaxRadius is double now
                && panel.KnownRadiusMeters is double known && Math.Abs(now - known) >= SameRadiusMeters:
                panel.KnownRadiusMeters = now;
                // Only the first change after our Set is its echo; a later one
                // came from elsewhere, even back to our value.
                bool isOurs = IsAwaitedEcho(now);
                _awaitedEcho = null;
                if (!isOurs) _notify(new AnchorNotice.RadiusChanged(now));
                break;
        }
    }

    private bool IsAwaitedEcho(double radius) =>
        _awaitedEcho is double sent && Math.Abs(sent - radius) < SameRadiusMeters;

    // The ring shows the server's radius again, also when that never changed.
    private Task EndPreviewAsync() =>
        _drawing is null ? Task.CompletedTask : DrawAsync(() => _drawing.EndPreviewAsync(Data), "End anchor preview");

    // A chart that fails holds up no command.
    private async Task DrawAsync(Func<Task> draw, string what)
    {
        try { await draw(); }
        catch (Exception ex) { _toasts.LogException(ex, what); }
    }
}
