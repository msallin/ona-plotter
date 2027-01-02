using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.Routes;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// Code-behind for the Map page: the lists of the waypoints, notes and
/// regions, the actions of their popups, the opening and saving of the region
/// dialog, and the actions of the route popups. The dialog of the waypoints and
/// notes is in <c>Map.PinEditing.razor.cs</c>.
///
/// Razor source-generates the Map class from Map.razor; this partial
/// composes into the same class. Fields declared here are visible
/// from the markup and the razor-level @code section, and vice versa.
/// </summary>
public partial class Map
{
    // ---- What the popups ask for --------------------------------------

    /// <summary>Does <paramref name="act"/> to what a popup is about, as the
    /// store has it now; tells the helm when it is gone meanwhile.</summary>
    private Task WithAsync<T>(ResourceKind kind, T? item, Func<T, Task> act) where T : class
    {
        if (item is not null) return act(item);
        Toasts.NotFound(kind);
        return Task.CompletedTask;
    }

    // ---- Waypoint (delete, go, edit, share) --------------------------
    // Layers and the popups both delete through these, so each delete is asked
    // about once.
    public Task DeleteWaypoint(string id) => Toasts.ConfirmDeleteAsync(Confirmations, ResourceKind.Waypoint,
        () => ResourceStore.GetWaypoint(id), wp => ShortId.NameOr(wp.Name, id),
        () => ResourceStore.DeleteWaypointAsync(id), refuses: RefusesMobDelete);

    // A MOB's waypoint is persistent history: the helm can revisit where the
    // casualty was. The popup hides its Delete button for one, but it may show
    // the waypoint from before it was a MOB's.
    private bool RefusesMobDelete(SignalkWaypoint wp, string label)
    {
        if (!wp.IsMob) return false;
        Toasts.Warning($"MOB waypoint '{label}' cannot be deleted (persistent history)");
        return true;
    }

    public Task NavigateToWaypointById(string id) =>
        WithAsync(ResourceKind.Waypoint, ResourceStore.GetWaypoint(id), NavigateToWaypoint);

    public Task WaypointEdit(string id) => WithAsync(ResourceKind.Waypoint, ResourceStore.GetWaypoint(id), wp =>
    {
        OpenWaypointEditDialog(wp);
        return InvokeAsync(StateHasChanged);
    });

    /// <summary>Shares the waypoint as the text another plotter can paste
    /// (<see cref="SharedPin"/>).</summary>
    public Task WaypointShare(string id) => WithAsync(ResourceKind.Waypoint, ResourceStore.GetWaypoint(id), wp =>
    {
        if (wp.Latitude is { } lat && wp.Longitude is { } lon)
            return ShareService.ShareTextAsync(wp.DisplayName, SharedPin.Text(wp, lat, lon, ShareStamp.Now(SignalkClient, Time)));
        TellNoPosition(wp.DisplayName);
        return Task.CompletedTask;
    });

    // ---- Note (delete, go, edit, share, focus) -----------------------
    public Task DeleteNote(string id) => Toasts.ConfirmDeleteAsync(Confirmations, ResourceKind.Note,
        () => ResourceStore.GetNote(id), note => ShortId.NameOr(note.Title, id), () => ResourceStore.DeleteNoteAsync(id));

    public Task NavigateToNoteById(string id) => WithAsync(ResourceKind.Note, ResourceStore.GetNote(id), NavigateToNote);

    public Task NoteEdit(string id) => WithAsync(ResourceKind.Note, ResourceStore.GetNote(id), note =>
    {
        OpenNoteEditDialog(note);
        return InvokeAsync(StateHasChanged);
    });

    /// <summary>As <see cref="WaypointShare"/>.</summary>
    public Task NoteShare(string id) => WithAsync(ResourceKind.Note, ResourceStore.GetNote(id), note =>
    {
        string name = ShortId.NameOr(note.Title, id);
        if (note.Position is { } at)
            return ShareService.ShareTextAsync(name, SharedPin.Text(note, at.Latitude, at.Longitude, ShareStamp.Now(SignalkClient, Time)));
        TellNoPosition(name);
        return Task.CompletedTask;
    });

    private async Task FocusNote(SignalkNote note)
    {
        if (note.Position is null)
        {
            TellNoPosition(ShortId.NameOr(note.Title, note.Id));
            return;
        }
        if (!IsChartOpen()) return;
        chartPanelOpen = false;
        await DisableFollowAsync();
        Layers.View.PanTo(note.Position.Latitude, note.Position.Longitude);
        Layers.NotesRegions.OpenNotePopup(note.Id);
    }

    // ---- Region (create, save, delete, focus, show/hide) -------------
    // The open dialog; null when there is none.
    private RegionDraft? _regionDraft;
    // The last pick opens the next dialog, so a helm who mostly draws polygons
    // does not pick that every time.
    private RegionShape _regionShape = RegionShape.Circle;
    // The controller's to keep; the page starts with them shown.
    private bool RegionsVisible => _live?.Resources.RegionsVisible ?? true;

    private void CreateRegion(double lat, double lon)
    {
        contextMenuVisible = false;
        _regionDraft = new RegionDraft(lat, lon, _regionShape);
        DrawRegionDraft(_regionDraft);
    }

    // The chart shows the circle the dialog would save, so its size is seen
    // before it is; a polygon has none.
    private void DrawRegionDraft(RegionDraft draft)
    {
        _regionShape = draft.Shape;
        if (draft.Shape == RegionShape.Circle)
            Layers.NotesRegions.SetCirclePreview(draft.Lat, draft.Lon, draft.RadiusMeters);
        else ClearCirclePreview();
    }

    private void ClearCirclePreview() => Layers.NotesRegions.ClearCirclePreview();

    private void CancelRegionDialog()
    {
        _regionDraft = null;
        ClearCirclePreview();
    }

    // The name and the hazard flag show in the edit's bar, the description
    // goes along for the save.
    private async Task StartPolygonFromDialog(RegionDraft draft)
    {
        // While the helm keeps an edit that is open, the dialog stays too.
        if (!await EnterEditAsync() || _regionDraft != draft) return;
        _regionDraft = null;
        StartPolygonEdit(new NewRegion(draft.Id, draft.Title.Trim(), draft.Description, draft.IsHazard));
    }

    private Task SaveRegion(RegionDraft draft) => RegionSaves.RunAsync(ct => SaveRegionInner(draft, ct));

    // As for a drawn one, only a save that succeeded ends it: after any other
    // the dialog is still there with what the helm entered.
    private async Task SaveRegionInner(RegionDraft draft, CancellationToken ct)
    {
        var entered = draft.Entered;
        string title = string.IsNullOrWhiteSpace(entered.Title)
            ? $"Region {Time.GetLocalNow():HH:mm}"
            : entered.Title;
        ResourceWriteResult<SignalkRegion> r;
        try
        {
            r = await ResourceStore.CreateCircleRegionAsync(
                new NewRegion(draft.Id, title, entered.Description, entered.IsHazard),
                draft.Lat, draft.Lon, entered.RadiusMeters, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Toasts.LogException(ex, $"Save region '{title}'");
            return;
        }
        if (!r.Success)
        {
            Toasts.Error($"Save region '{title}' failed: {r.Error}");
            return;
        }
        Toasts.Success($"Saved region '{title}'{RegionsHiddenNote}");
        // The helm may have closed the dialog meanwhile, and opened it anew.
        // Once the save was given up the dialog is the helm's again.
        if (ct.IsCancellationRequested || _regionDraft != draft) return;
        if (draft.Entered.Equals(entered)) CancelRegionDialog();
        else
        {
            // The next save writes it over this one, at the same id.
            if (draft.Title == entered.Title) draft.Title = title;
            Toasts.Warning(ChangedWhileSaving("region"));
        }
    }

    /// <summary>For a region that was saved while the helm has the regions
    /// hidden: it is not on the chart, its hazard alarm is on.</summary>
    private string RegionsHiddenNote => RegionsVisible ? "" : "; regions are hidden on the chart";

    public Task DeleteRegion(string id) => Toasts.ConfirmDeleteAsync(Confirmations, ResourceKind.Region,
        () => ResourceStore.GetRegion(id), region => ShortId.NameOr(region.Name, id), () => ResourceStore.DeleteRegionAsync(id));

    public Task EditRegion(string id) => WithAsync(ResourceKind.Region, ResourceStore.GetRegion(id), async region =>
    {
        await EditRegion(region);
        // The popup is not the page's: its press renders nothing here.
        StateHasChanged();
    });

    // --- Route popup actions -------------------------------------------
    //
    // Starting a route is in Map.RouteFollowing.razor.cs.

    /// <summary>
    /// Jumps the active route to a specific 0-based leg index. Wired to a
    /// tap on a non-active waypoint of the route polyline (the chart
    /// skips the next-WP marker, which is already the target): the
    /// "tap a WP to make it the next leg" gesture for re-routing on the
    /// fly without entering edit mode. Asks before re-routing.
    /// </summary>
    public Task JumpToRouteWaypoint(string routeId, int pointIndex)
        // Drawn anew this moment, there is no telling what the tap was for.
        => SetNextWaypointAsync(pointIndex, _live!.ActiveRoute.DrawnPoints(Data) is { } points && points.RouteId == routeId
            && pointIndex < points.Coords.Length ? points : null, confirm: true);

    /// <summary>
    /// Makes a waypoint of the active route the
    /// next one. Shared by the waypoint tap (<see cref="JumpToRouteWaypoint"/>)
    /// and the chart menu's "Make WP N next" row.
    /// </summary>
    /// <remarks>
    /// The helm can act on a stale dot or menu a moment after a course
    /// change: on another route, or in the other direction, the number
    /// names another waypoint.
    /// <paramref name="confirm"/> guards the single tap, which can land by
    /// accident mid-passage; the menu path is already a deliberate
    /// two-step choice, so it commits at once and offers Undo instead.
    /// </remarks>
    /// <param name="pointIndex">Its index.</param>
    /// <param name="seen">The route as the helm saw it; null when that is not
    /// known.</param>
    private async Task SetNextWaypointAsync(int pointIndex, RoutePoints? seen, bool confirm)
    {
        int wpNumber = pointIndex + 1;
        var leg = RouteLeg.Of(Data);
        if (seen is null || leg.RouteId != seen.RouteId || leg.Reverse != seen.Reverse)
        {
            Toasts.Error($"Skip to WP {wpNumber} failed: {RouteLegMoves.CourseChanged}");
            return;
        }
        if (leg.Index == pointIndex)
        {
            // Only reachable when the leg moved after the menu opened
            // (the tap and the menu never offer the current next WP).
            if (!confirm) Toasts.Info($"WP {wpNumber} is already next");
            return;
        }
        if (RouteStepBack.RefusalOf(leg, pointIndex, ResourceStore.GetRoute) is { } refusal)
        {
            Toasts.Error($"Skip to WP {wpNumber} failed: {refusal}");
            return;
        }

        if (confirm)
        {
            string routeLabel = Data.ActiveRouteName is { } name ? $"'{name}'" : "the active route";
            bool ok = await Confirmations.ConfirmAsync(
                $"Skip to waypoint {wpNumber} of {routeLabel}?", "Skip");
            if (!ok) return;
            // The leg may have moved on under the dialog; the waypoint was
            // chosen on that route in that direction.
            // The course is compared with it once more.
            leg = leg with { Index = Data.ActiveRoutePointIndex };
        }

        if (!await Toasts.CommandAsync($"Skip to WP {wpNumber}", () => RouteRequests.MakeNextAsync(seen, pointIndex))) return;

        string done = NextWaypointToast(leg.Index, pointIndex);
        // Undo needs the leg to go back to; without a server pointIndex
        // there is nothing exact to restore, so a plain toast it is.
        if (confirm || leg.Index is not int undoIndex)
        {
            Toasts.Success(done);
            return;
        }
        Toasts.ShowAction(done, "Undo", () => UndoNextWaypointAsync(seen, pointIndex, undoIndex),
            ToastLevel.Success);
    }

    // "Skipped to WP 4" forward, "Back to WP 2" onto a passed waypoint.
    private static string NextWaypointToast(int? previousIndex, int pointIndex) =>
        previousIndex is int p && pointIndex < p
            ? $"Back to WP {pointIndex + 1}"
            : $"Skipped to WP {pointIndex + 1}";

    // Undo of a menu "Make WP N next": puts back undoIndex, but only what
    // that change did. If the course switched or the leg moved since
    // (another plotter, auto-advance), the old index would re-route
    // whatever is active now.
    private Task UndoNextWaypointAsync(RoutePoints seen, int madeNext, int undoIndex) =>
        Toasts.CommandAsync("Undo", () => RouteRequests.MakeNextAsync(seen, undoIndex, onlyFrom: madeNext),
            success: NextWaypointToast(madeNext, undoIndex));

    public async Task DeleteRouteById(string id, bool isTemporary)
    {
        // The request refuses a route that is followed by the time it is sent.
        // Off the server a route leaves the chart by itself, but it is not
        // known there whether for good, so only here the switch is forgotten.
        bool isGone = await Toasts.ConfirmDeleteAsync(Confirmations, ResourceKind.Route,
            () => ResourceStore.GetRoute(id), route => ShortId.NameOr(route.Name, id),
            () => isTemporary ? RouteRequests.DeleteTemporaryAsync(id) : RouteRequests.DeleteAsync(id));
        if (!isGone || !EnabledRoutes.Contains(id)) return;
        await (_live is { } live ? live.SavedRoutes.ForgetAsync(id) : KeepRouteChoiceAsync(id, enabled: false));
    }

    /// <summary>
    /// Stops the currently-active SignalK course. Called from the
    /// "Stop navigation" button on the active-route popup (tap the polyline
    /// while a route is active). Mirrors the bottom-bar Stop Navigation
    /// button so the helm has two paths to the same action - the bar
    /// for "fast access while overlooking the chart", the popup for
    /// "I'm already pointing at the route I want to dismiss".
    /// </summary>
    public Task StopRouteNavigation() => StopNavigation();

    private async Task FocusRegion(SignalkRegion region)
    {
        if (region.OuterRings.Count == 0)
        {
            Toasts.Warning($"Region '{region.DisplayName}' has no outline to show on the chart");
            return;
        }
        chartPanelOpen = false;
        // If the user hid regions via the "On chart" toggle, clicking Show
        // on a region row should still land them at it. Un-hide first
        // so the polygon is actually on the map when the bounds-fit
        // runs; otherwise Show is a silent no-op which is confusing.
        if (!RegionsVisible)
        {
            ToggleRegionsVisible(true);
        }
        await DisableFollowAsync();
        var free = await _hudLayout.FreeAreaAsync();
        Layers.NotesRegions.FocusRegion(region.Id, free);
    }

    /// <summary>
    /// Turns follow off for a pan to something on the chart (vessel, note,
    /// region, waypoint), which the next fix would otherwise undo.
    /// </summary>
    private async Task DisableFollowAsync()
    {
        // Also when it is off already: it may be waiting to come back.
        Layers.View.LetGoOfBoat();
        if (!follow) return;
        follow = false;
        await Settings.SetFollowBoatAsync(false);
    }

    // The panel lists regions, and their switch, only once the chart has them.
    private void ToggleRegionsVisible(bool visible) => _live!.Resources.SetRegionsVisible(visible, _regions.Items);
}
