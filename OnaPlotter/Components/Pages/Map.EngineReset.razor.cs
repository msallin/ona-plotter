using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// The page half of the engine reset protocol (contract §9.1, the Map
/// page's reset): the relative-plot fallback while the chart engine has no
/// GPU context, the re-push of everything this page put on the chart when
/// the context comes back, and a deferred reinit on a tile stall.
/// <see cref="MapEngineReset"/> owns the order and the deferral,
/// <see cref="MapPageResetSteps"/> what each step re-pushes; the page
/// answers its <see cref="IMapResetPage"/> below, each operation idempotent
/// and a no-op while its controller does not exist yet.
/// </summary>
public partial class Map : IMapResetPage
{
    [Inject] private ILogger<RelativePlotModel> RelativePlotLogger { get; set; } = null!;

    private MapEngineReset? _engineReset;
    private IMapEngineHealth? _engineHealth;
    private RelativePlotModel? _relativePlot;
    // The active route's overlay is hidden for its edit (EditRoute); a
    // fresh renderer starts it shown, so a reset hides it again before
    // ActiveRouteController.ResetAsync.
    private bool _activeOverlayHidden;
    // The last frame's course line, for the fallback's first picture.
    private FrameCourseLine? _lastCourse;
    // An engine that cannot rebuild itself is said once per page.
    private bool _reinitUnavailableSaid;
    private OnaPlotter.Components.Map.RelativePlotFallback? _fallback;

    /// <summary>The one model the fallback draws; built every tick while
    /// the context is lost.</summary>
    private RelativePlotModel RelativePlot => _relativePlot ??= new RelativePlotModel(RelativePlotLogger);

    /// <summary>True while the chart engine has no GPU context: the
    /// fallback shows and <c>.map-container</c> carries
    /// <c>chart-engine-lost</c>.</summary>
    private bool ChartEngineLost => _engineReset is { ContextLost: true };

    /// <summary>An edit the helm has in progress: a route or polygon edit, a
    /// measurement and, when <paramref name="anchorMove"/> counts too, an
    /// anchor move. A reinit waits for all of them. The GL context menu
    /// (<see cref="MapInitRequest.Edits"/>) stays shut only for the edits
    /// that own the chart's presses, as on the Leaflet chart: the anchor's
    /// handle captures its own drag.</summary>
    private sealed class PageEdits(Map page, bool anchorMove) : IEditSessionState
    {
        public bool IsActive => page.routeEditMode || page.polygonEditMode || page.measureActive
            || (anchorMove && page._anchor.IsMoving);
    }

    /// <summary>Hooks the reset to the engine's health, once the map is up
    /// and the controllers exist.</summary>
    private void AttachEngineReset(MapSurfaces surfaces)
    {
        _engineReset = new MapEngineReset(new MapPageResetSteps(this), new PageEdits(this, anchorMove: true), surfaces.Reinit,
            () => SignalkClient.IsConnected, Time, Logger);
        _engineHealth = surfaces.Health;
        _engineHealth.ContextLost += HandleEngineContextLost;
        _engineHealth.ContextRestored += HandleEngineContextRestored;
        _engineHealth.TilesStalled += HandleEngineTilesStalled;
    }

    private void DetachEngineReset()
    {
        if (_engineHealth is { } health)
        {
            health.ContextLost -= HandleEngineContextLost;
            health.ContextRestored -= HandleEngineContextRestored;
            health.TilesStalled -= HandleEngineTilesStalled;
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

    private void HandleEngineContextRestored() => _ = RunOnPageAsync(() =>
    {
        if (_engineReset is not { } reset || _disposing) return Task.CompletedTask;
        // The flag drops before the first await; the re-push runs after a
        // yield, once this render took the fallback away.
        var done = reset.OnContextRestoredAsync();
        StateHasChanged();
        return done;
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
    /// picture while the context is lost (only the fallback re-renders), and
    /// a deferred reinit once the edit that held it ended. A failure here is
    /// logged once per streak and never reaches the tick.</summary>
    private void TickEngineReset(FrameRotation rotation, FrameCourseLine? course)
    {
        _lastCourse = course;
        if (_engineReset is not { } reset) return;
        try
        {
            if (reset.ContextLost)
            {
                UpdateRelativePlot(rotation, course);
                if (_fallback is not null) _ = _fallback.RefreshAsync();
            }
            PollDeferredReinit();
            PollHeldFallback();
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

    private EngineFallbackHold? _fallbackHold;

    /// <summary>What a reload would lose or cut off.</summary>
    private bool HoldsReload => HasInputOpen || HasWriteUnderWay;

    /// <summary>The helm has something open that is not stored. A
    /// measurement is drawn again in a moment, so it does not count.</summary>
    private bool HasInputOpen => ShapeEditing || _pinDraft is not null || regionDialogVisible || AnchorPanelOpen
        || Confirmations.IsPending;

    /// <summary>A request whose answer the helm has yet to hear, or an edit's
    /// draft on its way out, which would be offered again.</summary>
    private bool HasWriteUnderWay => RouteSaves.InFlight || RegionSaves.InFlight || PinSaves.InFlight
        || _routeEditsEnding > 0 || _anchor.IsBusy || AnchorDrop.RequestInFlight || _anchor.IsRaising || _mobOpInFlight;

    /// <summary>A drop, a raise or a stop was sent and the stream has yet to show
    /// it: the warning when it never does would be lost. On a live link
    /// these waits end within seconds. Null without one: they last, and the
    /// chart must not.</summary>
    private bool? AwaitsConfirmation => SignalkClient.IsConnected
        ? AnchorDrop.Pending || _anchor.IsRaiseUnsettled || StopFlow.StopInProgress
        : null;

    /// <summary>The engine failed: <paramref name="reload"/> replaces it by
    /// Leaflet, once nothing on the page holds it.</summary>
    private void FallBackWhenPageAllows(Action reload)
    {
        _fallbackHold ??= new EngineFallbackHold(() => HoldsReload, Toasts, () => AwaitsConfirmation, Time);
        _fallbackHold.Set(reload);
        PollHeldFallback();
    }

    private void PollHeldFallback()
    {
        if (_fallbackHold?.Release() is not { } reload) return;
        _ = RunOnPageAsync(async () =>
        {
            // First the render that takes the edit's NavigationLock away:
            // until then the browser asks before it reloads.
            StateHasChanged();
            await Task.Yield();
            if (_disposing) return;
            // The helm may have opened something meanwhile: that holds it too.
            _fallbackHold!.Set(reload);
            _fallbackHold.Release()?.Invoke();
        });
    }

    private void UpdateRelativePlot(FrameRotation rotation, FrameCourseLine? course)
    {
        var plot = RelativePlot;
        plot.Begin(RelativePlotOwnShip.From(Data, rotation),
            _surfaces?.ControlState.Orientation ?? mapOrientation, Time.GetUtcNow().UtcDateTime);
        if (_aisController is not null) plot.AddTargets(_aisController.LatestTargets);
        RelativePlotMobs.AddTo(plot, _waypoints.Items, NotificationStore);
        plot.SetLeg(course);
        plot.SetAnchor(_anchorSync?.RingFor(Data));
        plot.End();
    }

    /// <summary>The active route overlay's edit hide, recorded so a reset
    /// can hide it again.</summary>
    private async Task SetActiveOverlayHiddenAsync(bool hidden)
    {
        if (_routeJs is null) return;
        _activeOverlayHidden = hidden;
        await _routeJs.SetActiveOverlayHiddenAsync(hidden);
    }

    // IMapResetPage: one controller call each, a no-op while the
    // controller does not exist (MapPageResetSteps holds the rules).
    bool IMapResetPage.IsLive => !_disposing && mapInitialized && _surfaces is not null;

    Task IMapResetPage.ResetActiveMobsAsync() =>
        _resources?.ResetActiveMobsAsync(_waypoints.Items) ?? Task.CompletedTask;

    Task IMapResetPage.ResetAisAsync() => _aisController?.ResetAsync(Data) ?? Task.CompletedTask;

    Task IMapResetPage.ReplayControlStateAsync() =>
        _surfaces is not null && _controlsJs is not null && _aisJs is not null
            ? MapControlStateReplay.ReplayAsync(_surfaces.ControlState, _controlsJs, _aisJs)
            : Task.CompletedTask;

    Task IMapResetPage.PushDisplaySettingsAsync() => _displaySettings?.PushAllAsync() ?? Task.CompletedTask;

    void IMapResetPage.SendOwnShipFrame()
    {
        // A fresh renderer holds no own-ship overlay: the next frame sends
        // all of it, and goes now rather than at the next delta.
        _frameBuilder.InvalidateRenderer();
        _lastSentFrame = null;
        HandleDataChangedThrottled();
    }

    IReadOnlyCollection<string> IMapResetPage.ShownSavedRouteIds => enabledRoutes;

    bool IMapResetPage.ActiveRouteDraws(string routeId) => _activeRouteSync?.SuppressesSavedRoute(routeId) == true;

    Task IMapResetPage.AddSavedRouteAsync(string routeId) =>
        _routes.Find(routeId) is { } route ? AddRouteToMap(route) : Task.CompletedTask;

    bool IMapResetPage.ActiveOverlayHidden => _activeOverlayHidden;

    Task IMapResetPage.HideActiveOverlayAsync() =>
        _routeJs?.SetActiveOverlayHiddenAsync(true) ?? Task.CompletedTask;

    Task IMapResetPage.ResetActiveRouteAsync() => _activeRouteSync?.ResetAsync() ?? Task.CompletedTask;

    Task IMapResetPage.ResetOtherResourcesAsync() =>
        _resources?.ResetRestAsync(_waypoints.Items, _notes.Items, _regions.Items) ?? Task.CompletedTask;

    bool IMapResetPage.CirclePreviewShown => regionDialogVisible && newRegionMode == "circle";

    Task IMapResetPage.ShowCirclePreviewAsync() => UpdateCirclePreview();

    Task IMapResetPage.ResetAtonsAsync() => _atonController?.ResetAsync() ?? Task.CompletedTask;

    Task IMapResetPage.ResetMarinePoisAsync() => _marinePoi?.ResetAsync() ?? Task.CompletedTask;

    Task IMapResetPage.ResetWeatherAsync() => _weather?.ResetAsync() ?? Task.CompletedTask;

    Task IMapResetPage.ResetServerTrackAsync() => _serverTrack?.ResetAsync() ?? Task.CompletedTask;

    Task IMapResetPage.ResetChartsAsync() => _charts?.ResetAsync() ?? Task.CompletedTask;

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
