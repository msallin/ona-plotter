using Microsoft.JSInterop;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Json;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// Code-behind for the Map page: the lists of the waypoints, notes and
/// regions, the actions of their popups, the region dialog, and the actions
/// of the route popups. The dialog of the waypoints and notes is in
/// <c>Map.PinEditing.razor.cs</c>.
///
/// Razor source-generates the Map class from Map.razor; this partial
/// composes into the same class. Fields declared here are visible
/// from the markup and the razor-level @code section, and vice versa.
/// </summary>
public partial class Map
{
    // ---- Waypoint (delete, focus, go, edit, share) -------------------
    private List<SignalkWaypoint> loadedWaypoints = [];

    /// <summary>Invoked from the waypoint popup's Delete button.</summary>
    [JSInvokable]
    public Task DeleteWaypoint(string id)
        => DeleteWaypointCore(id, loadedWaypoints.FirstOrDefault(w => w.Id == id));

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
        // Delete button when isMob, but the JSInvokable is the trust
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

    /// <summary>Popup-side Focus: pan the map to the waypoint and
    /// dismiss other panels. Mirror of <see cref="FocusWaypoint"/>
    /// (the layers-panel button), exposed as a JSInvokable so the
    /// popup-side action can call it directly without round-tripping
    /// through the parent page's EventCallback chain.</summary>
    [JSInvokable]
    public async Task WaypointFocus(string id)
    {
        var wp = loadedWaypoints.FirstOrDefault(w => w.Id == id);
        if (wp is null) { Toasts.Warning("Waypoint not found"); return; }
        await FocusWaypoint(wp);
    }

    /// <summary>Popup-side Go: PUT the waypoint as the SignalK
    /// course destination. Mirror of <see cref="NavigateToWaypoint"/>
    /// so the affordance is identical from the layers panel and the
    /// popup.</summary>
    [JSInvokable]
    public async Task WaypointGoTo(string id)
    {
        var wp = loadedWaypoints.FirstOrDefault(w => w.Id == id);
        if (wp is null) { Toasts.Warning("Waypoint not found"); return; }
        await NavigateToWaypoint(wp);
    }

    /// <summary>Popup-side Edit: open the same dialog used for
    /// Create, pre-filled with the waypoint's current name +
    /// description. A single-field prompt would hide the description
    /// and force two trips (one to rename, a separate flow to edit
    /// description); the reused dialog gives a single edit surface.</summary>
    [JSInvokable]
    public Task WaypointEdit(string id)
    {
        var wp = loadedWaypoints.FirstOrDefault(w => w.Id == id);
        if (wp is null) { Toasts.Warning("Waypoint not found"); return Task.CompletedTask; }
        OpenWaypointEditDialog(wp);
        StateHasChanged();
        return Task.CompletedTask;
    }

    /// <summary>Popup-side Share: build a GeoJSON Feature for the
    /// waypoint (point + name / createdAt properties) and hand it to
    /// <see cref="ShareService"/> which owns the file-transfer +
    /// toast surface shared with the Note and MOB share paths.</summary>
    [JSInvokable]
    public async Task WaypointShare(string id)
    {
        var wp = loadedWaypoints.FirstOrDefault(w => w.Id == id);
        if (wp?.Latitude is null || wp.Longitude is null)
        {
            Toasts.Warning("Waypoint not found"); return;
        }
        var feature = new GeoJsonShareWaypointFeature(
            "Feature",
            new GeoJsonPointGeometry("Point", [wp.Longitude.Value, wp.Latitude.Value]),
            new GeoJsonShareWaypointProperties(
                Name: wp.Name,
                CreatedAt: wp.CreatedAt?.ToString("o", System.Globalization.CultureInfo.InvariantCulture)));
        string json = System.Text.Json.JsonSerializer.Serialize(
            feature, OnaGeoJsonContext.Default.GeoJsonShareWaypointFeature);
        string title = string.IsNullOrWhiteSpace(wp.Name) ? "Waypoint" : wp.Name!;
        await ShareService.ShareTextAsync(title, json);
    }

    // ---- Note (delete, go, edit, share, focus, show/hide) ------------
    private List<SignalkNote> loadedNotes = [];
    private bool notesVisible = true;

    /// <summary>Invoked from the note popup's Delete button.</summary>
    [JSInvokable]
    public Task DeleteNote(string id)
    {
        string label = loadedNotes.FirstOrDefault(n => n.Id == id)?.Title ?? id;
        return Toasts.DeleteAsync("note", label, () => ResourceStore.DeleteNoteAsync(id));
    }

    /// <summary>Invoked from the JS popup's Go button: PUT the note's
    /// position as the SignalK course destination. Mirrors the
    /// layers-panel NavigateToNote on Map.razor; lives here as a
    /// JSInvokable so the popup-side action can call straight from
    /// the marker without round-tripping through the parent page's
    /// EventCallback chain.</summary>
    [JSInvokable]
    public async Task NoteGoTo(string id)
    {
        var note = loadedNotes.FirstOrDefault(n => n.Id == id);
        if (note?.Position is null)
        {
            Toasts.Warning("Note not found"); return;
        }
        try
        {
            var r = await SetOwnCourseAsync(() => CourseApi.SetDestinationPositionAsync(note.Position.Latitude, note.Position.Longitude));
            if (!r.Success)
            {
                Toasts.Error($"Navigate failed: {r.Error ?? "server rejected"}");
                return;
            }
            Toasts.Success($"Navigating to {(string.IsNullOrWhiteSpace(note.Title) ? "note" : note.Title)}");
        }
        catch (Exception ex) { Toasts.LogException(ex, "Navigate"); }
    }

    /// <summary>Invoked from the JS popup's Edit button: open the
    /// same dialog used for Add Note, pre-filled with the current
    /// title + description. A single-field prompt would hide the
    /// description and force two trips (one to rename, a separate flow
    /// to edit description); the reused dialog gives a single edit
    /// surface.
    /// </summary>
    [JSInvokable]
    public Task NoteEdit(string id)
    {
        var note = loadedNotes.FirstOrDefault(n => n.Id == id);
        if (note is null) { Toasts.Warning("Note not found"); return Task.CompletedTask; }
        OpenNoteEditDialog(note);
        StateHasChanged();
        return Task.CompletedTask;
    }

    /// <summary>Invoked from the JS popup's Share button: build a
    /// GeoJSON Feature for the note (point geometry + title /
    /// description / createdAt properties) and hand it to
    /// <see cref="ShareService"/>. The helm gets the system share
    /// sheet on iPad / Android Chrome; on the desktop the JSON
    /// copies to clipboard with a toast.</summary>
    [JSInvokable]
    public async Task NoteShare(string id)
    {
        var note = loadedNotes.FirstOrDefault(n => n.Id == id);
        if (note?.Position is null) { Toasts.Warning("Note not found"); return; }

        // Inline GeoJSON build: notes are a small one-off shape, no
        // benefit to reusing ResourceExporter (which targets routes /
        // tracks). Coordinates per GeoJSON spec are [lon, lat].
        var feature = new GeoJsonShareNoteFeature(
            "Feature",
            new GeoJsonPointGeometry("Point", [note.Position.Longitude, note.Position.Latitude]),
            new GeoJsonShareNoteProperties(
                Title: note.Title,
                Description: note.Description,
                CreatedAt: note.CreatedAt?.ToString("o", System.Globalization.CultureInfo.InvariantCulture)));
        string json = System.Text.Json.JsonSerializer.Serialize(
            feature, OnaGeoJsonContext.Default.GeoJsonShareNoteFeature);
        string title = string.IsNullOrWhiteSpace(note.Title) ? "Note" : note.Title!;
        await ShareService.ShareTextAsync(title, json);
    }

    private async Task FocusNote(SignalkNote note)
    {
        if (_controlsJs is null || _resourceJs is null || note.Position is null) return;
        chartPanelOpen = false;
        // Un-hide first so the pin's popup actually has something to
        // open - hidden notes have no marker instance in the JS side
        // and openNotePopup would silently no-op.
        if (!notesVisible)
        {
            await ToggleNotesVisible(true);
        }
        await DisableFollowAsync();
        await _controlsJs.PanToAsync(note.Position.Latitude, note.Position.Longitude);
        await _resourceJs.OpenNotePopupAsync(note.Id);
    }

    private async Task ToggleNotesVisible(bool visible)
    {
        notesVisible = visible;
        if (_resources is null) return;
        await _resources.SetNotesVisibleAsync(visible, loadedNotes);
    }

    // ---- Region (create, save, delete, focus, show/hide) -------------
    private bool regionDialogVisible;
    // "circle" - quick radius preset; "polygon" - freeform draw. Mode
    // toggle lives inside the Add Region dialog; we keep the last choice
    // as the default for next time so a user who mostly draws polygons
    // doesn't re-pick every time.
    private string newRegionMode = "circle";
    private string newRegionTitle = "";
    private string newRegionDescription = "";
    private double newRegionRadiusMeters = 250;
    // Where the dialog was opened: the context menu's position moves on with
    // its next opening, which the dialog does not block.
    private (double Lat, double Lon) _newRegionAt;
    // The id of the region the dialog creates, one for each opening, however
    // often its save is tried.
    private string _newRegionId = "";
    /// <summary>Hazard flag picked in the Add Region dialog. Applies
    /// to both Circle and Polygon paths so the helm sets it once
    /// up front for either shape. Defaults false; reset on every
    /// dialog open.</summary>
    private bool newRegionIsHazard;
    private List<SignalkRegion> loadedRegions = [];
    private bool regionsVisible = true;

    // Radius presets for circle-region creation. Covers typical
    // anchorage / watch-area / no-go scales without a free-form input
    // that would require validation. 1 nm = 1852 m.
    private static readonly (double Meters, string Label)[] RegionRadiusPresets =
    [
        (100, "100 m"),
        (250, "250 m"),
        (500, "500 m"),
        (1_852, "1 nm"),
        (3_704, "2 nm"),
    ];

    private async Task CreateRegionHere()
    {
        contextMenuVisible = false;
        regionDialogVisible = true;
        _newRegionAt = (contextMenuLat, contextMenuLon);
        _newRegionId = ResourceId.New();
        newRegionTitle = "";
        newRegionDescription = "";
        newRegionRadiusMeters = 250;
        newRegionIsHazard = false;
        // Default mode is the last pick (newRegionMode persists within the
        // session); draw the preview immediately if circle is the choice
        // so the user sees the real size before touching a radius chip.
        if (newRegionMode == "circle") await UpdateCirclePreview();
    }

    // Mode switch from the dialog toggle. Clears the preview when the
    // user flips to Polygon because the polygon flow doesn't use it.
    private async Task SetRegionMode(string mode)
    {
        newRegionMode = mode;
        if (mode == "circle") await UpdateCirclePreview();
        else await ClearCirclePreview();
    }

    // Radius chip click. Persist the pick via newRegionRadiusMeters and
    // refresh the preview so the user can tune the size visually.
    private async Task PickRegionRadius(double meters)
    {
        newRegionRadiusMeters = meters;
        await UpdateCirclePreview();
    }

    private async Task UpdateCirclePreview()
    {
        if (_resourceJs is null) return;
        await _resourceJs.SetCirclePreviewAsync(_newRegionAt.Lat, _newRegionAt.Lon, newRegionRadiusMeters);
    }

    private async Task ClearCirclePreview()
    {
        if (_resourceJs is null) return;
        await _resourceJs.ClearCirclePreviewAsync();
    }

    // Cancel button path. Close the dialog AND clear the preview so we
    // don't leave a ghost circle floating over the map.
    private async Task CancelRegionDialog()
    {
        regionDialogVisible = false;
        await ClearCirclePreview();
    }

    private Task SaveRegion() => RegionSaves.RunAsync(SaveRegionInner);

    // As for a drawn one, only a save that succeeded ends it: after any other
    // the dialog is still there with what the helm entered.
    private async Task SaveRegionInner(CancellationToken ct)
    {
        string id = _newRegionId;
        var entered = EnteredCircle();
        string title = string.IsNullOrWhiteSpace(entered.Title)
            ? $"Region {Time.GetLocalNow():HH:mm}"
            : entered.Title;
        ResourceWriteResult<SignalkRegion> r;
        try
        {
            r = await ResourceStore.CreateCircleRegionAsync(
                new NewRegion(id, title, entered.Description, entered.IsHazard),
                _newRegionAt.Lat, _newRegionAt.Lon, entered.RadiusMeters, ct);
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
        if (ct.IsCancellationRequested || !regionDialogVisible || _newRegionId != id) return;
        if (EnteredCircle() == entered) await CancelRegionDialog();
        else
        {
            // The next save writes it over this one, at the same id.
            if (newRegionTitle == entered.Title) newRegionTitle = title;
            Toasts.Warning(ChangedWhileSaving("region"));
        }
    }

    private (string Title, string Description, double RadiusMeters, bool IsHazard) EnteredCircle() =>
        (newRegionTitle, newRegionDescription, newRegionRadiusMeters, newRegionIsHazard);

    /// <summary>For a region that was saved while the helm has the regions
    /// hidden: it is not on the chart, its hazard alarm is on.</summary>
    private string RegionsHiddenNote => regionsVisible ? "" : "; regions are hidden on the chart";

    [JSInvokable]
    public Task DeleteRegion(string id)
    {
        string label = loadedRegions.FirstOrDefault(rg => rg.Id == id)?.DisplayName ?? id;
        return Toasts.DeleteAsync("region", label, () => ResourceStore.DeleteRegionAsync(id));
    }

    /// <summary>Popup-side Edit gesture. The region popup's Edit button
    /// fires this with the region's id; we look up the cached
    /// <c>SignalkRegion</c> and hand it to the existing
    /// <c>EditRegion(SignalkRegion)</c> path used by the Layers-panel
    /// Edit button. Same code, two entry points; the popup just
    /// short-circuits the "open Layers panel, find the row" flow for
    /// the helm who tapped the region directly on the chart.</summary>
    [JSInvokable]
    public async Task EditRegion(string id)
    {
        var region = loadedRegions.FirstOrDefault(rg => rg.Id == id);
        if (region is null)
        {
            Toasts.Warning($"Region '{id}' not found - it may have been deleted from another plotter");
            return;
        }
        await EditRegion(region);
    }

    // --- Route popup actions -------------------------------------------
    //
    // Activated from the tap-to-popup on a saved route polyline. The
    // popup surfaces Activate + Delete in a single tap on the line so
    // the helm doesn't have to open the Layers panel and walk through
    // half a dozen taps for the common "pick this route" flow.
    //
    // Matching JS calls:
    //   dotNetRef.invokeMethodAsync('ActivateRouteById', id)
    //   dotNetRef.invokeMethodAsync('DeleteRouteById', id)

    [JSInvokable]
    public async Task ActivateRouteById(string id)
    {
        var route = availableRoutes.FirstOrDefault(r => r.Id == id);
        if (route is null) { Toasts.Error("Route not found"); return; }

        // If a DIFFERENT route is already the active course, don't
        // silently switch - one stray tap on the route-popup Activate
        // button would drop whatever navigation is running. Prompt so
        // the intent is explicit. No prompt when:
        //   - nothing is active (first activation)
        //   - this exact route is already active (re-activating is a no-op)
        // EndsWith on `/{id}` rather than Contains: a substring match
        // could mis-classify an unrelated route whose id happens to
        // sit inside the active href as "already active" and skip the
        // prompt.
        if (Data.HasActiveCourse && !string.IsNullOrEmpty(Data.ActiveRouteHref)
            && !IsActiveRoute(id))
        {
            var prompt = !string.IsNullOrEmpty(Data.ActiveRouteName)
                ? $"Replace active course '{Data.ActiveRouteName}' with '{route.Name ?? route.Id}'?"
                : $"Replace the active course with '{route.Name ?? route.Id}'?";
            bool ok = await Confirmations.ConfirmAsync(prompt);
            if (!ok) return;
        }

        await NavigateRouteInternal(route);
    }

    /// <summary>
    /// Jumps the active route to a specific 0-based leg index. Wired to a
    /// tap on a non-active waypoint of the route polyline (the pulsing
    /// next-WP marker is skipped since it's already the target): the
    /// "tap a WP to make it the next leg" gesture for re-routing on the
    /// fly without entering edit mode. Asks before re-routing.
    /// </summary>
    [JSInvokable]
    public Task JumpToRouteWaypoint(string routeId, int pointIndex)
        => _activeRouteSync is { } sync && !string.IsNullOrEmpty(routeId) && pointIndex >= 0
            ? SetNextWaypointAsync(new(pointIndex, routeId, sync.DrawnReverse), confirm: true)
            : Task.CompletedTask;

    /// <summary>
    /// Makes waypoint <paramref name="wp"/> of the active route the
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
    private async Task SetNextWaypointAsync(PressedWaypoint wp, bool confirm)
    {
        int pointIndex = wp.Index;
        int wpNumber = pointIndex + 1;
        var leg = RouteLeg.Of(Data);
        if (leg.RouteId != wp.RouteId || leg.Reverse != wp.Reverse)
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

        if (confirm)
        {
            string routeLabel = Data.ActiveRouteName is { Length: > 0 } n ? $"'{n}'" : "the active route";
            bool ok = await Confirmations.ConfirmAsync(
                $"Skip to waypoint {wpNumber} of {routeLabel}?");
            if (!ok) return;
            // The leg may have moved on under the dialog; the waypoint was
            // chosen on that route in that direction.
            leg = leg with { Index = Data.ActiveRoutePointIndex };
        }

        try
        {
            var r = await CourseApi.MoveLegAsync(leg, pointIndex);
            if (!r.Success)
            {
                Toasts.Error($"Skip to WP {wpNumber} failed: {r.Error ?? "server rejected"}");
                return;
            }
        }
        catch (Exception ex)
        {
            Toasts.LogException(ex, $"Skip to WP {wpNumber}");
            return;
        }

        string done = NextWaypointToast(leg.Index, pointIndex);
        // Undo needs the leg to go back to; without a server pointIndex
        // there is nothing exact to restore, so a plain toast it is.
        if (confirm || leg.Index is not int undoIndex)
        {
            Toasts.Success(done);
            return;
        }
        Toasts.ShowAction(done, "Undo", () => UndoNextWaypointAsync(leg with { Index = pointIndex }, undoIndex),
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
    private async Task UndoNextWaypointAsync(RouteLeg madeNext, int undoIndex)
    {
        try
        {
            var r = await CourseApi.MoveLegAsync(madeNext, undoIndex);
            if (r.Success) Toasts.Success(NextWaypointToast(madeNext.Index, undoIndex));
            else Toasts.Error($"Undo failed: {r.Error ?? "server rejected"}");
        }
        catch (Exception ex) { Toasts.LogException(ex, "Undo"); }
    }

    [JSInvokable]
    public async Task DeleteRouteById(string id)
    {
        string label = availableRoutes.FirstOrDefault(rt => rt.Id == id)?.Name ?? id;
        // Off the server it leaves the chart by itself, but it is not known
        // there whether for good, so only here the switch is forgotten.
        bool wasEnabled = enabledRoutes.Contains(id);
        bool isGone = await Toasts.DeleteAsync("route", label, () => ResourceStore.DeleteRouteAsync(id));
        if (!isGone || !wasEnabled) return;
        enabledRoutes.Remove(id);
        await Settings.SetEnabledRoutesAsync(enabledRoutes);
    }

    /// <summary>
    /// Stops the currently-active SignalK course. Called from the
    /// "Deactivate" button on the active-route popup (tap the polyline
    /// while a route is active). Mirrors the bottom-bar Stop Navigation
    /// button so the helm has two paths to the same action - the bar
    /// for "fast access while overlooking the chart", the popup for
    /// "I'm already pointing at the route I want to dismiss".
    /// </summary>
    [JSInvokable]
    public Task DeactivateActiveRoute() => StopNavigation();

    // Thin wrapper around the private NavigateRoute logic so JSInvokable
    // activation can reuse it without duplicating the try/catch.
    //
    // Note on anchor / route relationship: route activation does NOT
    // auto-raise the anchor. The reverse direction stays (dropping the
    // anchor clears any active course - see SyncServerAnchorAsync /
    // ToggleAnchor) because anchoring is the more decisive intent: a
    // boat that just dropped the hook is unambiguously not under way.
    // Going the other direction (activating a route) does NOT mean the
    // helm has actually lifted the anchor yet - they may be planning
    // the next leg while still on the hook. Auto-raising on activate
    // would be wrong for that workflow and surprise users who aren't
    // ready to leave.
    private async Task NavigateRouteInternal(SignalkRoute route)
    {
        try
        {
            var r = await SetOwnCourseAsync(() => CourseApi.SetActiveRouteAsync(route.Id));
            if (r.Success)
            {
                Toasts.Success($"Navigating route '{route.Name ?? route.Id}'");

                // Reminder, not an action: if the helm activates a
                // route while still anchored, the boat will start
                // moving but the server's anchor watch is still armed.
                // The drag alarm rule fires the moment the boat leaves
                // the anchor radius, blasting ANCHOR DRAG repeatedly.
                // We deliberately don't auto-raise (per user spec -
                // they may be planning the next leg from the hook),
                // but we DO surface a non-blocking note so the helm
                // remembers to raise before getting under way.
                if (Data.AnchorActive)
                {
                    Toasts.Show("Anchor still active - raise it before getting under way to silence the drag alarm",
                        ToastLevel.Info, durationSec: 8);
                }
                // Force an immediate route draw instead of waiting for
                // the next delta tick to notice the href change.
                if (_activeRouteSync is not null)
                    await _activeRouteSync.SyncAsync(Data, enabledRoutes, availableRoutes);
            }
            else Toasts.Error($"Start route failed: {r.Error ?? "server rejected"}");
        }
        catch (Exception ex) { Toasts.LogException(ex, "Start route"); }
    }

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
        if (!regionsVisible)
        {
            await ToggleRegionsVisible(true);
        }
        await DisableFollowAsync();
        var free = await FreeAreaAsync();
        if (_resourceJs is not null) await _resourceJs.FocusRegionAsync(region.Id, region.OuterRings[0], free);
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
        if (!follow) return;
        follow = false;
        await Settings.SetFollowBoatAsync(false);
        if (_controlsJs is not null) await _controlsJs.SetFollowAsync(false);
    }

    private async Task ToggleRegionsVisible(bool visible)
    {
        regionsVisible = visible;
        if (_resources is null) return;
        await _resources.SetRegionsVisibleAsync(visible, loadedRegions);
    }

}
