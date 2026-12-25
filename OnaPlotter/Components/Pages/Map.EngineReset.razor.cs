using Microsoft.AspNetCore.Components;
using OnaPlotter.Engine;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// The page's side of a lost GPU context (contract §9.1): the relative-plot
/// fallback while the chart engine cannot draw, and a reinit on a tile stall,
/// deferred while the helm edits. The engine brings the chart back itself.
/// <see cref="MapEngineReset"/> owns the lost flag and the reinit's rules.
/// </summary>
public partial class Map
{
    [Inject] private ILogger<RelativePlotModel> RelativePlotLogger { get; set; } = null!;

    private MapEngineReset? _engineReset;
    private IMapEngineHealth? _engineHealth;
    private RelativePlotModel? _relativePlot;
    // The last frame's course line, for the fallback's first picture.
    private FrameCourseLine? _lastCourse;
    // An engine that cannot rebuild itself is said once per page.
    private bool _reinitUnavailableSaid;
    private OnaPlotter.Components.Map.RelativePlotFallback? _fallback;

    /// <summary>The one model the fallback draws; built every tick while
    /// the fallback shows.</summary>
    private RelativePlotModel RelativePlot => _relativePlot ??= new RelativePlotModel(RelativePlotLogger);

    /// <summary>True while the chart engine has no GPU context, or failed and
    /// has not recovered: the fallback shows and <c>.map-container</c> carries
    /// <c>chart-engine-lost</c>.</summary>
    private bool ChartEngineLost => _engineReset is { ContextLost: true } || _mapReady.HasFailed;

    /// <summary>An edit the helm has in progress: a route or polygon edit, a
    /// measurement and, when <paramref name="anchorMove"/> counts too, an
    /// anchor move. A reinit waits for all of them. The chart's context menu
    /// (<see cref="MapInitRequest.Edits"/>) stays shut only for the edits
    /// that own the chart's presses: the anchor's handle captures its own
    /// drag.</summary>
    private sealed class PageEdits(Map page, bool anchorMove) : IEditSessionState
    {
        public bool IsActive => page.routeEditMode || page.polygonEditMode || page.measureActive
            || (anchorMove && page._anchor.IsMoving);
    }

    /// <summary>Hooks the reset to the engine's health, once the map is up
    /// and the controllers exist.</summary>
    private void AttachEngineReset(MapSurfaces surfaces)
    {
        _engineReset = new MapEngineReset(new PageEdits(this, anchorMove: true), surfaces.Reinit,
            () => SignalkClient.IsConnected, Time);
        _engineHealth = surfaces.Health;
        _engineHealth.ContextLost += HandleEngineContextLost;
        _engineHealth.ContextRestored += HandleEngineContextRestored;
        _engineHealth.TilesStalled += HandleEngineTilesStalled;
        _engineHealth.Failed += HandleEngineFailed;
        // It may have failed to start before this.
        if (_engineHealth.HasFailed) HandleEngineFailed();
    }

    private void DetachEngineReset()
    {
        if (_engineHealth is { } health)
        {
            health.ContextLost -= HandleEngineContextLost;
            health.ContextRestored -= HandleEngineContextRestored;
            health.TilesStalled -= HandleEngineTilesStalled;
            health.Failed -= HandleEngineFailed;
        }
        _engineHealth = null;
        _engineReset?.Dispose();
    }

    private void HandleEngineContextLost() => _ = RunOnPageAsync(() =>
    {
        if (_engineReset is not { } reset || _disposing) return Task.CompletedTask;
        reset.OnContextLost();
        // The picture at once, from the last frame.
        UpdateRelativePlot(_lastRotation ?? default, _lastCourse);
        StateHasChanged();
        return Task.CompletedTask;
    });

    /// <summary>The engine draws nothing: the fallback shows, with the
    /// notice over it (<c>ChartUnavailable</c>), until the engine recovers
    /// (<see cref="MapReadyHook"/> renders both).</summary>
    private void HandleEngineFailed() => _ = RunOnPageAsync(() =>
    {
        if (_disposing) return Task.CompletedTask;
        UpdateRelativePlot(_lastRotation ?? default, _lastCourse);
        StateHasChanged();
        return Task.CompletedTask;
    });

    private void HandleEngineContextRestored() => _ = RunOnPageAsync(() =>
    {
        if (_engineReset is not { } reset || _disposing) return Task.CompletedTask;
        reset.OnContextRestored();
        StateHasChanged();
        return Task.CompletedTask;
    });

    private void HandleEngineTilesStalled() => _ = RunOnPageAsync(() =>
    {
        if (_engineReset is not { } reset || _disposing) return Task.CompletedTask;
        ReportReinit(reset.RequestReinit());
        return Task.CompletedTask;
    });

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

    /// <summary>Per data tick, after the chart's own pushes: the fallback's
    /// picture while it shows (only the fallback re-renders), and
    /// a deferred reinit once the edit that held it ended. A failure here is
    /// logged once per streak and never reaches the tick.</summary>
    private void TickEngineReset(FrameRotation rotation, FrameCourseLine? course)
    {
        _lastCourse = course;
        if (_engineReset is null) return;
        try
        {
            if (ChartEngineLost)
            {
                UpdateRelativePlot(rotation, course);
                if (_fallback is not null) _ = _fallback.RefreshAsync();
            }
            PollDeferredReinit();
            _plotFailure.Recover();
        }
        catch (Exception ex)
        {
            if (_plotFailure.ShouldLog()) Logger.LogHandledError("[map] relative plot update failed", ex);
        }
    }

    private LogGate _plotFailure;

    /// <summary>A deferred reinit once the edit that held it ended: from the
    /// data tick and after every render (an edit ends with one).</summary>
    private void PollDeferredReinit()
    {
        if (_engineReset?.PollDeferred() is { } outcome) ReportReinit(outcome);
    }

    private void UpdateRelativePlot(FrameRotation rotation, FrameCourseLine? course)
    {
        var plot = RelativePlot;
        plot.Begin(RelativePlotOwnShip.From(Data, rotation), mapOrientation, Time.GetUtcNow().UtcDateTime);
        if (_aisController is not null) plot.AddTargets(_aisController.LatestTargets);
        RelativePlotMobs.AddTo(plot, _waypoints.Items, NotificationStore);
        plot.SetLeg(course);
        plot.SetAnchor(_anchorSync?.RingFor(Data));
        plot.End();
    }

    /// <summary>Runs <paramref name="work"/> on the renderer's dispatcher;
    /// a page going away swallows it.</summary>
    private async Task RunOnPageAsync(Func<Task> work)
    {
        try { await InvokeAsync(work); }
        catch (ObjectDisposedException) { }
        catch (Microsoft.JSInterop.JSDisconnectedException) { }
        catch (Exception ex)
        {
            Logger.LogHandledError("[map] engine reset handler failed", ex);
        }
    }
}
