namespace OnaPlotter.Services.Map;

/// <summary>
/// What the Map page's reset steps reach (contract §9.1): one operation per
/// controller call, each a no-op while its controller (or the surface it
/// draws on) does not exist yet, and the page state the steps decide on.
/// The Map page implements it; <see cref="MapPageResetSteps"/> holds the
/// steps' rules.
/// </summary>
public interface IMapResetPage
{
    /// <summary>The map is up and the page is not going: false, and no
    /// step does anything.</summary>
    bool IsLive { get; }

    /// <summary><c>MapResourceController.ResetActiveMobsAsync</c> with the
    /// loaded waypoints.</summary>
    Task ResetActiveMobsAsync();

    /// <summary><c>AisLayerController.ResetAsync</c>: a full snapshot.</summary>
    Task ResetAisAsync();

    /// <summary><c>MapControlStateReplay.ReplayAsync</c> from the recorded
    /// control state.</summary>
    Task ReplayControlStateAsync();

    /// <summary><c>MapDisplaySettingsController.PushAllAsync</c>: every
    /// settings-driven display value.</summary>
    Task PushDisplaySettingsAsync();

    /// <summary>The frame caches forgotten and an own-ship frame sent now.</summary>
    void SendOwnShipFrame();

    /// <summary><c>ServerAnchorController.ResetAsync</c>; false, with
    /// nothing done, while the anchor controller or surface does not exist.</summary>
    Task<bool> ResetAnchorWatchAsync();

    /// <summary>The anchor's move handle is on (<c>_anchorMoveActive</c>).</summary>
    bool AnchorMoveActive { get; }

    Task ShowAnchorMoveAsync();

    /// <summary>A radar overlay runs (the page is not going and a radar is
    /// enabled).</summary>
    bool RadarOverlayRunning { get; }

    /// <summary><c>RadarOverlayManager.ResetAsync</c>.</summary>
    Task ResetRadarAsync();

    /// <summary>The saved routes the helm has on.</summary>
    IReadOnlyCollection<string> ShownSavedRouteIds { get; }

    /// <summary>The active route's overlay draws this saved route
    /// (<c>ActiveRouteController.SuppressesSavedRoute</c>).</summary>
    bool ActiveRouteDraws(string routeId);

    /// <summary>The saved route drawn (nothing when it is not loaded).</summary>
    Task AddSavedRouteAsync(string routeId);

    /// <summary>The active route's overlay is hidden for its edit.</summary>
    bool ActiveOverlayHidden { get; }

    Task HideActiveOverlayAsync();

    /// <summary><c>ActiveRouteController.ResetAsync</c>.</summary>
    Task ResetActiveRouteAsync();

    /// <summary><c>MapResourceController.ResetRestAsync</c>: the other
    /// waypoints, the notes and regions.</summary>
    Task ResetOtherResourcesAsync();

    /// <summary>The region dialog shows its circle preview.</summary>
    bool CirclePreviewShown { get; }

    Task ShowCirclePreviewAsync();

    Task ResetAtonsAsync();

    Task ResetMarinePoisAsync();

    Task ResetWeatherAsync();

    Task ResetServerTrackAsync();

    /// <summary>The server track's layer is on (the local trail rides with
    /// it).</summary>
    bool ServerTrackShown { get; }

    Task ReseedLocalTrailAsync();

    /// <summary><c>ChartLayerController.ResetAsync</c>.</summary>
    Task ResetChartsAsync();
}

/// <summary>
/// The Map page's reset steps (contract §9.1): what each
/// <see cref="MapEngineResetStep"/> re-pushes, and in which order within
/// the step. <see cref="MapEngineReset"/> owns the order of the steps and
/// which ones a reset runs; the page owns the controllers
/// (<see cref="IMapResetPage"/>).
/// </summary>
public sealed class MapPageResetSteps(IMapResetPage page) : IMapEngineResetSteps
{
    public async Task RunAsync(MapEngineResetStep step)
    {
        if (!page.IsLive) return;
        switch (step)
        {
            case MapEngineResetStep.Distress:
                await page.ResetActiveMobsAsync();
                break;
            case MapEngineResetStep.Ais:
                await page.ResetAisAsync();
                break;
            case MapEngineResetStep.ControlState:
                await page.ReplayControlStateAsync();
                break;
            case MapEngineResetStep.DisplaySettings:
                await page.PushDisplaySettingsAsync();
                break;
            case MapEngineResetStep.OwnShip:
                page.SendOwnShipFrame();
                break;
            case MapEngineResetStep.Anchor:
                await ResetAnchorAsync();
                break;
            case MapEngineResetStep.Radar:
                // Only overlays that run: a restart closes and reopens their
                // spoke sockets, which nothing else needs.
                if (page.RadarOverlayRunning) await page.ResetRadarAsync();
                break;
            case MapEngineResetStep.Routes:
                await ResetRoutesAsync();
                break;
            case MapEngineResetStep.Resources:
                await page.ResetOtherResourcesAsync();
                if (page.CirclePreviewShown) await page.ShowCirclePreviewAsync();
                break;
            case MapEngineResetStep.Marks:
                await page.ResetAtonsAsync();
                await page.ResetMarinePoisAsync();
                break;
            case MapEngineResetStep.Overlays:
                await page.ResetWeatherAsync();
                await page.ResetServerTrackAsync();
                break;
            case MapEngineResetStep.LocalTrail:
                if (page.ServerTrackShown) await page.ReseedLocalTrailAsync();
                break;
            case MapEngineResetStep.Charts:
                await page.ResetChartsAsync();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(step), step, null);
        }
    }

    // The server anchor as last drawn (with the anchor panel's preview), then
    // the panel's move handle.
    private async Task ResetAnchorAsync()
    {
        if (!await page.ResetAnchorWatchAsync()) return;
        if (page.AnchorMoveActive) await page.ShowAnchorMoveAsync();
    }

    // The saved routes the helm has on (but the one the active overlay
    // draws), the edit's hide of the active overlay, then the active route:
    // ActiveRouteController.ResetAsync wants both done first.
    private async Task ResetRoutesAsync()
    {
        // A copy: a Layers toggle during the awaits changes the set.
        foreach (var id in page.ShownSavedRouteIds.ToArray())
        {
            if (!page.ActiveRouteDraws(id)) await page.AddSavedRouteAsync(id);
        }
        if (page.ActiveOverlayHidden) await page.HideActiveOverlayAsync();
        await page.ResetActiveRouteAsync();
    }
}
