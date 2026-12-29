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
    // ---- Waypoint (delete, focus, go, edit, share) -------------------
    /// <summary>Invoked from the waypoint popup's Delete button.</summary>
    public Task DeleteWaypoint(string id)
        => DeleteWaypointCore(id, _waypoints.Find(id));

    /// <param name="wp">The waypoint when the caller has it; null when the
    /// id is not in the loaded list.</param>
    private async Task DeleteWaypointCore(string id, SignalkWaypoint? wp)
    {
        // Resolve a helm-readable label up front so the failure toasts
        // can name the waypoint that didn't delete; helm bulk-deleting
        // shouldn't have to guess which one threw.
        string label = wp?.Name ?? id;

        // MOB waypoints are persistent history per the safety contract
        // (cleared MOBs flip isActive=false but stay on the chart so
        // the helm can revisit "where the casualty was"). Delete is
        // refused with a helm-facing toast; the popup also hides the
        // Delete button when isMob, but this method is the trust
        // boundary - a stale UI shouldn't bypass the contract.
        // The store copy is checked too: a delta can turn the waypoint
        // into a MOB before this page's copy has been refreshed.
        switch (WaypointDeleteGuard.Check(wp, ResourceStore.GetWaypoint(id)))
        {
            case WaypointDeleteVerdict.IsMob:
                Toasts.Warning($"MOB waypoint '{label}' cannot be deleted (persistent history)");
                return;
            case WaypointDeleteVerdict.Unknown:
                Toasts.Warning("Waypoint not found");
                return;
        }

        await Toasts.DeleteAsync("waypoint", label, () => ResourceStore.DeleteWaypointAsync(id));
    }

    /// <summary>Popup-side Go: PUT the waypoint as the SignalK
    /// course destination. Mirror of <see cref="NavigateToWaypoint"/>
    /// so the affordance is identical from the layers panel and the
    /// popup.</summary>
    public async Task WaypointGoTo(string id)
    {
        var wp = _waypoints.Find(id);
        if (wp is null) { Toasts.Warning("Waypoint not found"); return; }
        await NavigateToWaypoint(wp);
    }

    /// <summary>Popup-side Edit: open the same dialog used for
    /// Create, pre-filled with the waypoint's current name +
    /// description. A single-field prompt would hide the description
    /// and force two trips (one to rename, a separate flow to edit
    /// description); the reused dialog gives a single edit surface.</summary>
    public Task WaypointEdit(string id)
    {
        var wp = _waypoints.Find(id);
        if (wp is null) { Toasts.Warning("Waypoint not found"); return Task.CompletedTask; }
        OpenWaypointEditDialog(wp);
        StateHasChanged();
        return Task.CompletedTask;
    }

    /// <summary>Popup-side Share: the waypoint as the text another plotter
    /// can paste (<see cref="SharedPin"/>).</summary>
    public async Task WaypointShare(string id)
    {
        var wp = _waypoints.Find(id);
        if (wp?.Latitude is not { } lat || wp.Longitude is not { } lon)
        {
            Toasts.Warning("Waypoint not found"); return;
        }
        string title = string.IsNullOrWhiteSpace(wp.Name) ? "Waypoint" : wp.Name!;
        await ShareService.ShareTextAsync(title, SharedPin.Text(wp, lat, lon, ShareStamp.Now(SignalkClient, Time)));
    }

    // ---- Note (delete, go, edit, share, focus) -----------------------
    /// <summary>Invoked from the note popup's Delete button.</summary>
    public Task DeleteNote(string id)
    {
        string label = _notes.Find(id)?.Title ?? id;
        return Toasts.DeleteAsync("note", label, () => ResourceStore.DeleteNoteAsync(id));
    }

    /// <summary>Run by the popup's Go button: PUT the note's
    /// position as the SignalK course destination. Mirrors the
    /// layers-panel NavigateToNote on Map.razor.</summary>
    public async Task NoteGoTo(string id)
    {
        var note = _notes.Find(id);
        if (note?.Position is null)
        {
            Toasts.Warning("Note not found"); return;
        }
        await NavigateToNote(note);
    }

    /// <summary>Run by the popup's Edit button: open the same dialog used for
    /// Add Note, pre-filled with the current title + description. A
    /// single-field prompt would hide the description and force two trips
    /// (one to rename, a separate flow to edit description); the reused
    /// dialog gives a single edit surface.
    /// </summary>
    public Task NoteEdit(string id)
    {
        var note = _notes.Find(id);
        if (note is null) { Toasts.Warning("Note not found"); return Task.CompletedTask; }
        OpenNoteEditDialog(note);
        StateHasChanged();
        return Task.CompletedTask;
    }

    /// <summary>Run by the popup's Share button, as
    /// <see cref="WaypointShare"/>.</summary>
    public async Task NoteShare(string id)
    {
        var note = _notes.Find(id);
        if (note?.Position is not { } at) { Toasts.Warning("Note not found"); return; }
        string title = string.IsNullOrWhiteSpace(note.Title) ? "Note" : note.Title!;
        await ShareService.ShareTextAsync(title, SharedPin.Text(note, at.Latitude, at.Longitude, ShareStamp.Now(SignalkClient, Time)));
    }

    private async Task FocusNote(SignalkNote note)
    {
        if (_map is null || note.Position is null) return;
        chartPanelOpen = false;
        await DisableFollowAsync();
        _map.Layers.View.PanTo(note.Position.Latitude, note.Position.Longitude);
        _map.Layers.NotesRegions.OpenNotePopup(note.Id);
    }

    // ---- Region (create, save, delete, focus, show/hide) -------------
    // The open dialog; null when there is none.
    private RegionDraft? _regionDraft;
    // The last pick opens the next dialog, so a helm who mostly draws polygons
    // does not pick that every time.
    private RegionShape _regionShape = RegionShape.Circle;
    // The controller's to keep; the page starts with them shown.
    private bool RegionsVisible => _resources?.RegionsVisible ?? true;

    private void CreateRegion(double lat, double lon)
    {
        contextMenuVisible = false;
        _regionDraft = new RegionDraft(lat, lon, _regionShape);
        DrawRegionDraft();
    }

    // The chart shows the circle the dialog would save, so its size is seen
    // before it is; a polygon has none.
    private void DrawRegionDraft()
    {
        if (_regionDraft is not { } draft) return;
        _regionShape = draft.Shape;
        if (draft.Shape == RegionShape.Circle)
            _map?.Layers.NotesRegions.SetCirclePreview(draft.Lat, draft.Lon, draft.RadiusMeters);
        else ClearCirclePreview();
    }

    private void ClearCirclePreview() => _map?.Layers.NotesRegions.ClearCirclePreview();

    private void CancelRegionDialog()
    {
        _regionDraft = null;
        ClearCirclePreview();
    }

    // The name and the hazard flag show in the edit's bar, the description
    // goes along for the save.
    private async Task StartPolygonFromDialog()
    {
        if (_regionDraft is not { } draft) return;
        // While the helm keeps an edit that is open, the dialog stays too.
        if (!await EnterEditAsync() || _regionDraft != draft) return;
        _regionDraft = null;
        StartPolygonEdit(new NewRegion(draft.Id, draft.Title.Trim(), draft.Description, draft.IsHazard));
        ClearCirclePreview();
    }

    private Task SaveRegion() => RegionSaves.RunAsync(SaveRegionInner);

    // As for a drawn one, only a save that succeeded ends it: after any other
    // the dialog is still there with what the helm entered.
    private async Task SaveRegionInner(CancellationToken ct)
    {
        if (_regionDraft is not { } draft) return;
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
        if (draft.Entered == entered) CancelRegionDialog();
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

    public Task DeleteRegion(string id)
    {
        string label = _regions.Find(id)?.DisplayName ?? id;
        return Toasts.DeleteAsync("region", label, () => ResourceStore.DeleteRegionAsync(id));
    }

    /// <summary>Popup-side Edit gesture. The region popup's Edit button
    /// fires this with the region's id; we look up the cached
    /// <c>SignalkRegion</c> and hand it to the existing
    /// <c>EditRegion(SignalkRegion)</c> path used by the Layers-panel
    /// Edit button. Same code, two entry points; the popup just
    /// short-circuits the "open Layers panel, find the row" flow for
    /// the helm who tapped the region directly on the chart.</summary>
    public async Task EditRegion(string id)
    {
        var region = _regions.Find(id);
        if (region is null)
        {
            Toasts.Warning($"Region '{id}' not found - it may have been deleted from another plotter");
            return;
        }
        await EditRegion(region);
    }

    // --- Route popup actions -------------------------------------------
    //
    // Starting a route is in Map.RouteFollowing.razor.cs.

    /// <summary>
    /// Jumps the active route to a specific 0-based leg index. Wired to a
    /// tap on a non-active waypoint of the route polyline (the
    /// next-WP marker is skipped since it's already the target): the
    /// "tap a WP to make it the next leg" gesture for re-routing on the
    /// fly without entering edit mode. Asks before re-routing.
    /// </summary>
    public Task JumpToRouteWaypoint(string routeId, int pointIndex)
        => _activeRouteSync is { } sync && !string.IsNullOrEmpty(routeId) && pointIndex >= 0
            // Drawn anew this moment, there is no telling what the tap was for.
            ? SetNextWaypointAsync(pointIndex, sync.DrawnPoints(Data) is { } points && points.RouteId == routeId
                && pointIndex < points.Coords.Length ? points : null, confirm: true)
            : Task.CompletedTask;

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
            string routeLabel = Data.ActiveRouteName is { Length: > 0 } n ? $"'{n}'" : "the active route";
            bool ok = await Confirmations.ConfirmAsync(
                $"Skip to waypoint {wpNumber} of {routeLabel}?");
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
        string label = _routes.Find(id)?.Name ?? id;
        // Off the server it leaves the chart by itself, but it is not known
        // there whether for good, so only here the switch is forgotten.
        bool wasEnabled = EnabledRoutes.Contains(id);
        bool isGone = await Toasts.DeleteAsync("route", label, 
            () => isTemporary ? RouteRequests.DeleteTemporaryAsync(id) : RouteRequests.DeleteAsync(id));
        if (isGone && wasEnabled && _savedRoutes is not null) await _savedRoutes.ForgetAsync(id);
    }

    /// <summary>
    /// Stops the currently-active SignalK course. Called from the
    /// "Deactivate" button on the active-route popup (tap the polyline
    /// while a route is active). Mirrors the bottom-bar Stop Navigation
    /// button so the helm has two paths to the same action - the bar
    /// for "fast access while overlooking the chart", the popup for
    /// "I'm already pointing at the route I want to dismiss".
    /// </summary>
    public Task DeactivateActiveRoute() => StopNavigation();

    private async Task FocusRegion(SignalkRegion region)
    {
        if (region.OuterRings.Count == 0)
        {
            Toasts.Warning($"Region '{region.DisplayName}' has no outline to show on the chart");
            return;
        }
        chartPanelOpen = false;
        // If the user hid regions via the Show toggle, clicking Focus
        // on a region row should still land them at it. Un-hide first
        // so the polygon is actually on the map when the bounds-fit
        // runs; otherwise Focus is a silent no-op which is confusing.
        if (!RegionsVisible)
        {
            ToggleRegionsVisible(true);
        }
        await DisableFollowAsync();
        var free = await FreeAreaAsync();
        _map?.Layers.NotesRegions.FocusRegion(region.Id, free);
    }

    /// <summary>
    /// Turns off follow-boat mode when the user explicitly pans to
    /// something on the map (vessel, note, region, waypoint). Without
    /// this the next position update re-centres on own boat and the
    /// user sees a flash of the target, then a snap back - the
    /// field-reported "goes to wrong location" bug. Shared helper so
    /// every Focus* path uses the same logic.
    /// </summary>
    private async Task DisableFollowAsync()
    {
        // Also when it is off already: it may be waiting to come back.
        _map?.Layers.View.LetGoOfBoat();
        if (!follow) return;
        follow = false;
        await Settings.SetFollowBoatAsync(false);
    }

    private void ToggleRegionsVisible(bool visible)
    {
        _resources?.SetRegionsVisible(visible, _regions.Items);
    }

}
