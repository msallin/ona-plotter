using OnaPlotter.Components.Map;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// The page's side of the anchor watch: what <see cref="AnchorWatchFlow"/>
/// tells the helm, in words, and what the panel shows. The flow has the rules
/// and the writes to the server.
/// </summary>
public partial class Map
{
    private AnchorWatchFlow _anchor = null!;

    private void CreateAnchorFlow() => _anchor = new AnchorWatchFlow(
        AnchorAlarmApi, SignalkClient, AnchorDrop, StopFlow, Toasts,
        notify: ShowAnchorNotice, render: () => InvokeAsync(StateHasChanged),
        isOtherEditOpen: () => ShapeEditing);

    private void AttachAnchor(IMapAnchorJs chart)
    {
        _anchorSync = new ServerAnchorController(
            chart,
            isSignalKConnected: () => SignalkClient.IsConnected,
            raiseTimeoutWarning: msg => Toasts.Warning(msg),
            time: Time);
        _anchor.Attach(chart, _anchorSync);
    }

    private bool AnchorPanelOpen => _anchor.Panel is not null;

    private async void HandleAnchorDropChanged()
    {
        try
        {
            await InvokeAsync(async () =>
            {
                await _anchor.HandleDropChangedAsync();
                StateHasChanged();
            });
        }
        catch (ObjectDisposedException) { }
    }

    private Task SetAnchorRadiusAsync(AnchorEditPanel.AnchorSetCommit commit) =>
        _anchor.SetRadiusAsync(commit.RadiusMeters, commit.FromAuto);

    // Kept for the next drop's Auto.
    private Task SetAnchorChainAsync(int meters) => Settings.SetAnchorChainLengthMetersAsync(meters);

    private void ShowAnchorNotice(AnchorNotice notice)
    {
        var (show, text) = Describe(notice);
        show(text);
    }

    private (Action<string> Show, string Text) Describe(AnchorNotice notice) => notice switch
    {
        AnchorNotice.Raised => (Toasts.Success, "Anchor raised"),
        AnchorNotice.RaiseUnanswered r => (Toasts.Error,
            "No answer to the anchor raise - the anchor watch may be gone, waiting to see" + StoppedNote(r.IsSetStopped)),
        AnchorNotice.Failed { Command: AnchorCommand.SetRadius, IsAnchorMoved: true } f =>
            (Toasts.Error, "Anchor moved, but the alarm radius is NOT set - " + Describe(f)),
        AnchorNotice.Failed { IsAnchorGone: true } f =>
            (Toasts.Error, Describe(f) + ". The anchor is gone all the same - there is no anchor watch"),
        AnchorNotice.Failed { IsAnchorReplaced: true } f =>
            (Toasts.Error, Describe(f) + ". The anchor was replaced elsewhere meanwhile - check the new one and its radius"),
        AnchorNotice.Failed f => (Toasts.Error, Describe(f) + StoppedNote(f.IsSetStopped)),
        AnchorNotice.RaiseInProgress =>
            (Toasts.Warning, "The anchor is being raised - radius and position are not sent"),
        AnchorNotice.DropPending =>
            (Toasts.Info, "Anchor drop sent - waiting for its position from the server"),
        AnchorNotice.DropInProgress => (Toasts.Info, "Anchor drop already in progress"),
        AnchorNotice.NoFix => (Toasts.Error, "No GPS fix - can't drop anchor"),
        AnchorNotice.Dropped d => (Toasts.Success, d.IsArmed
            ? "Anchor dropped"
            : "Anchor dropped - back down, then tap Auto or pick a radius"),
        AnchorNotice.DropUnanswered d => (Toasts.Warning,
            "No answer to the anchor drop - waiting to see whether it is down" + CourseNote(d.IsCourseActive)),
        AnchorNotice.DroppedElsewhere d => (Toasts.Warning,
            "An anchor is down already, dropped elsewhere - panel closed" + CourseNote(d.IsCourseActive)),
        AnchorNotice.CourseNotStopped c =>
            (Toasts.Error, $"Stop course failed: {c.Error ?? "server rejected"} - still navigating"),
        AnchorNotice.Moved => (Toasts.Success, "Anchor moved"),
        AnchorNotice.Superseded s => (Toasts.Warning, Describe(s)),
        AnchorNotice.AnchorGone =>
            (Toasts.Warning, "Anchor was raised by another plotter or the server - panel closed"),
        AnchorNotice.RadiusChanged r => (Toasts.Warning, $"Alarm radius changed elsewhere to {r.Meters:0} m"),
        _ => throw new ArgumentOutOfRangeException(nameof(notice)),
    };

    private static string CourseNote(bool isActive) => isActive ? ". The course is still active" : "";

    private static string StoppedNote(bool isStopped) => isStopped
        ? ". It stopped a change of the anchor's radius or position - check that and set it again" : "";

    private static string Describe(AnchorNotice.Superseded superseded)
    {
        string what = superseded.Why switch
        {
            AnchorSuperseded.SetElsewhere => "Alarm radius was set elsewhere - panel closed",
            AnchorSuperseded.ClearedElsewhere => "Alarm radius was cleared elsewhere - panel closed",
            AnchorSuperseded.RaisedElsewhere => "Anchor was raised elsewhere - panel closed",
            _ => "Anchor was moved elsewhere - panel closed",
        };
        return superseded.IsAnchorMoved ? "Anchor moved; " + char.ToLowerInvariant(what[0]) + what[1..] : what;
    }

    // The status tells a login role that may not write, and a missing or old
    // plugin, from the rest.
    private static string Describe(AnchorNotice.Failed failed)
    {
        string verb = failed.Command switch
        {
            AnchorCommand.Raise => "Raise",
            AnchorCommand.Drop => "Drop",
            AnchorCommand.Move => "Move anchor",
            _ => "Set radius",
        };
        return failed.Result.StatusCode switch
        {
            401 or 403 => $"{verb} failed: permission denied - check your SignalK login role",
            404 or 405 => $"{verb} failed: anchor plugin v2.0.0+ required (open SignalK admin -> App Store -> Anchor Alarm)",
            _ => $"{verb} failed: {failed.Result.Error ?? "see browser console"}",
        };
    }

    /// <summary>The line above the panel's title. For the radius what Auto adds
    /// up right now, so that it agrees with the chip; until there is an Auto
    /// radius, the rule of thumb for the depth, if there is one.</summary>
    private string? AnchorEyebrow(AnchorPanelStep step) => step == AnchorPanelStep.Drop
        ? "Drop Anchor, let out chain, then set radius."
        : AutoRadiusBreakdown() ?? AnchorRadiusHeuristic.DescribeDepth(Data.Depth);

    /// <summary>Auto chip preview: the radius the next tap on Auto will
    /// commit; null (chip renders as plain "Auto") when no signal is
    /// available yet. Maths in <see cref="AnchorRadiusHeuristic"/>.</summary>
    private int? AutoRadiusPreview() =>
        AutoRadiusParts() is { } p
            ? AnchorRadiusHeuristic.AutoRadiusMeters(p, Settings.AnchorAutoRadiusSafetyMargin)
            : null;

    /// <summary>Helm-readable breakdown behind <see cref="AutoRadiusPreview"/>
    /// for the Auto chip tooltip and the panel eyebrow; null when no
    /// preview is available.</summary>
    private string? AutoRadiusBreakdown() =>
        AutoRadiusParts() is { } p
            ? AnchorRadiusHeuristic.DescribeAuto(p, Settings.AnchorAutoRadiusSafetyMargin)
            : null;

    private AnchorRadiusHeuristic.AutoParts? AutoRadiusParts() =>
        AnchorRadiusHeuristic.ComputeAutoParts(new AnchorRadiusHeuristic.AutoInputs(
            PeakRadius: Data.AnchorPeakRadius,
            CurrentRadius: Data.AnchorCurrentRadius,
            AnchorLat: Data.AnchorLatitude,
            AnchorLon: Data.AnchorLongitude,
            // A stale fix is where the boat was, not how far it lies from
            // the anchor now: the heuristic goes without it.
            OwnLat: Data.IsPositionStale ? null : Data.Latitude,
            OwnLon: Data.IsPositionStale ? null : Data.Longitude,
            ChainLengthMeters: Settings.AnchorChainLengthMeters,
            DepthMeters: Data.Depth,
            TideHeightNow: Data.TideHeightNow,
            // Same low the ANCHOR TIDE alarm plans for, so the Auto
            // radius holds through the whole stay it covers; the plain
            // published low when the window holds none (no timeLow, or
            // a short look-ahead), as the radius always used it.
            TideHeightLow: OnaPlotter.Utilities.TidePrediction.LowestLowWater(
                Data.TideHeightLow, Data.TideTimeLow, Data.TideForecast,
                Time.GetUtcNow().UtcDateTime, Settings.AnchorTideHorizonHours)?.Level
                ?? Data.TideHeightLow));
}
