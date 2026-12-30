using OnaPlotter.Components.Map;
using Microsoft.AspNetCore.Components;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// The page's side of a lost GPU context (contract §9.1): the relative-plot
/// fallback while the chart engine cannot draw, and a reinit on a tile stall,
/// deferred while the helm edits. The engine brings the chart back itself.
/// <see cref="MapEngineRestart"/> owns the lost flag and the reinit's rules;
/// once the page has left it does nothing any more.
/// </summary>
public partial class Map
{
    [Inject] private ILogger<RelativePlotModel> RelativePlotLogger { get; set; } = null!;

    private RelativePlotModel? _relativePlot;
    // The last frame's course line, for the fallback's first picture.
    private FrameCourseLine? _lastCourse;
    // An engine that cannot rebuild itself is said once per page.
    private bool _reinitUnavailableSaid;
    private RelativePlotFallback? _fallback;

    /// <summary>The one model the fallback draws; built every tick while
    /// the fallback shows.</summary>
    private RelativePlotModel RelativePlot => _relativePlot ??= new RelativePlotModel(RelativePlotLogger);

    /// <summary>True while the chart engine has no GPU context, or failed and
    /// has not recovered: the fallback shows and <c>.map-container</c> carries
    /// <c>chart-engine-lost</c>.</summary>
    private bool ChartEngineLost => _live is { EngineRestart.ContextLost: true } || _mapReady.HasFailed;

    /// <summary>A route or polygon edit or a measurement is in progress, or,
    /// when <paramref name="anchorMove"/> counts too, an anchor move.</summary>
    private bool IsEditing(bool anchorMove) =>
        routeEditMode || polygonEditMode || measureActive || (anchorMove && _anchor.IsMoving);

    /// <summary>An edit the helm has in progress (<see cref="IsEditing"/>). A reinit waits for all of them. The chart's context menu
    /// (<see cref="MapInitRequest.Edits"/>) stays shut only for the edits
    /// that own the chart's presses: the anchor's handle captures its own
    /// drag.</summary>
    private sealed class PageEdits(Map page, bool anchorMove) : IEditSessionState
    {
        public bool IsActive => page.IsEditing(anchorMove);
    }

    /// <summary>Follows the engine's health, once the map is up and the
    /// controllers exist.</summary>
    private void AttachEngineHealth(IMapEngineHealth health)
    {
        health.ContextLost += HandleEngineContextLost;
        health.ContextRestored += HandleEngineContextRestored;
        health.TilesStalled += HandleEngineTilesStalled;
        health.Failed += HandleEngineFailed;
        // It may have failed to start before this.
        if (health.HasFailed) HandleEngineFailed();
    }

    private void DetachEngineHealth()
    {
        if (_live is not { Map.Health: var health } live) return;
        health.ContextLost -= HandleEngineContextLost;
        health.ContextRestored -= HandleEngineContextRestored;
        health.TilesStalled -= HandleEngineTilesStalled;
        health.Failed -= HandleEngineFailed;
        live.EngineRestart.Dispose();
    }

    private void HandleEngineContextLost() => HandleOnRenderer(() =>
    {
        _live!.EngineRestart.OnContextLost();
        // The picture at once, from the last frame.
        UpdateRelativePlot();
        StateHasChanged();
    });

    /// <summary>The engine draws nothing: the fallback shows, with the
    /// notice over it (<c>ChartUnavailable</c>), until the engine recovers
    /// (<see cref="MapReadyHook"/> renders both).</summary>
    private void HandleEngineFailed() => HandleOnRenderer(() =>
    {
        UpdateRelativePlot();
        StateHasChanged();
    });

    private void HandleEngineContextRestored() => HandleOnRenderer(() =>
    {
        _live!.EngineRestart.OnContextRestored();
        StateHasChanged();
    });

    private void HandleEngineTilesStalled() =>
        HandleOnRenderer(() => ReportReinit(_live!.EngineRestart.RequestReinit()));

    private void ReportReinit(MapEngineReinitOutcome outcome)
    {
        switch (outcome)
        {
            case MapEngineReinitOutcome.Started:
                Toasts.Warning("Chart tiles stopped loading: restarting the chart");
                break;
            case MapEngineReinitOutcome.Deferred:
                Toasts.Warning("Chart tiles stopped loading: the chart restarts once you finish editing");
                break;
            case MapEngineReinitOutcome.Unavailable when !_reinitUnavailableSaid:
                _reinitUnavailableSaid = true;
                Toasts.Warning("Chart tiles stopped loading");
                break;
        }
    }

    /// <summary>Per data and AIS tick, after the chart's own pushes: the
    /// fallback's picture while it shows (only the fallback re-renders), and a
    /// deferred reinit once the edit that held it ended.</summary>
    private void TickEngineHealth() => _dataTick.Run("engine health", this, static page =>
    {
        if (page.ChartEngineLost)
        {
            page.UpdateRelativePlot();
            if (page._fallback is not null) _ = page._fallback.RefreshAsync();
        }
        page.PollDeferredReinit();
    });

    /// <summary>A deferred reinit once the edit that held it ended: from the
    /// data tick and after every render (an edit ends with one).</summary>
    private void PollDeferredReinit()
    {
        if (_live?.EngineRestart.PollDeferred() is { } outcome) ReportReinit(outcome);
    }

    private void UpdateRelativePlot()
    {
        var plot = RelativePlot;
        plot.Begin(RelativePlotOwnShip.From(Data, _lastRotation ?? default), mapOrientation, Time.GetUtcNow().UtcDateTime);
        plot.AddTargets(_live!.Ais.LatestTargets);
        RelativePlotMobs.AddTo(plot, _waypoints.Items, NotificationStore);
        plot.SetLeg(_lastCourse);
        plot.SetAnchor(ServerAnchorController.RingFor(Data, _anchor.IsRaisePending));
        plot.End();
    }
}
