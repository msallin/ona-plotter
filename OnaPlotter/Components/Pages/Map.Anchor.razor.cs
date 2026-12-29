using OnaPlotter.Components.Map;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// The page's side of the anchor watch: it shows what
/// <see cref="AnchorWatchFlow"/> tells the helm, and the panel. The flow has the
/// rules and the writes to the server.
/// </summary>
public partial class Map
{
    private AnchorWatchFlow _anchor = null!;

    private void CreateAnchorFlow() => _anchor = new AnchorWatchFlow(
        AnchorAlarmApi, SignalkClient, AnchorDrop, StopFlow, Toasts,
        notify: ShowAnchorNotice, render: () => InvokeAsync(StateHasChanged),
        isOtherEditOpen: () => ShapeEditing);

    private void AttachAnchor(IMapLayerSource map)
    {
        _anchorSync = new ServerAnchorController(
            map,
            isSignalKConnected: () => SignalkClient.IsConnected,
            raiseTimeoutWarning: msg => Toasts.Warning(msg),
            time: Time);
        _anchor.Attach(map, _anchorSync);
    }

    private bool AnchorPanelOpen => _anchor.Panel is not null;

    private void HandleAnchorDropChanged() => HandleOnRenderer(() =>
    {
        _anchor.HandleDropChanged();
        StateHasChanged();
    });

    // The panel's Auto is as of the last render; a pin dragged since then needs
    // another. Without one there is nothing to send, and the render after this
    // shows Auto without a radius.
    private Task SetAnchorRadiusAsync(AnchorEditPanel.AnchorSetCommit commit)
    {
        if (_anchor.Panel is not { } panel) return Task.CompletedTask;
        double? radius = commit.FromAuto ? AnchorReadout(panel).AutoRadius : commit.RadiusMeters;
        return radius is double meters ? _anchor.SetRadiusAsync(meters, commit.FromAuto) : Task.CompletedTask;
    }

    // Kept for the next drop's Auto.
    private Task SetAnchorChainAsync(double meters) => Settings.SetAnchorChainLengthMetersAsync(meters);

    private void ShowAnchorNotice(AnchorNotice notice)
    {
        var (level, text) = AnchorNoticeText.Of(notice, Units);
        Action<string> show = level switch
        {
            ToastLevel.Error => Toasts.Error,
            ToastLevel.Warning => Toasts.Warning,
            ToastLevel.Success => Toasts.Success,
            _ => Toasts.Info,
        };
        show(text);
    }

    private AnchorPanelReadout AnchorReadout(AnchorPanel panel) => AnchorPanelReadout.Of(
        panel.Step,
        AnchorRadiusHeuristic.PartsFor(Data, _anchor.PendingPin, Settings.AnchorChainLengthMeters,
            Settings.AnchorTideHorizonHours, Time.GetUtcNow().UtcDateTime),
        Settings.AnchorAutoRadiusSafetyMargin, Data.Depth, Units,
        isAnchorDrawn: _anchorSync?.ServerAnchorDrawn == true);
}
