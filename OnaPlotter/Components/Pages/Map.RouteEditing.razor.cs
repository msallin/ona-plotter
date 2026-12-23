using System.Text.Json;
using Microsoft.JSInterop;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// Map-page partial: the edit of a route. It starts with
/// <see cref="StartRouteEdit"/> (a new one, from the Add menu),
/// <see cref="EditRoute"/> (Layers panel, popup) or
/// <see cref="RestoreRouteDraftAsync"/>, all through
/// <see cref="OpenRouteEditAsync"/>, and ends with a save that got through or
/// <see cref="CancelRouteEdit"/>. What a save writes decides
/// <see cref="RouteEdit"/>; what it shares with the edit of a region is in
/// <c>Map.Editing.razor.cs</c>.
/// </summary>
public partial class Map
{
    // ---- Route editing state -------------------------------------------
    // The edit that is open; null while none is. Every edit has one of its
    // own, so that what goes on after a wait can tell whether its edit is
    // still the open one.
    private RouteEdit? _routeEdit;
    // Keeps its draft from being offered while it is open, in other tabs too.
    private IDisposable? _routeEditHold;
    private bool routeEditMode => _routeEdit is not null;
    private string routeEditName = "";
    private string routeEditStats = "0 WP / 0 nm";
    // The drawing as of the last stats poll.
    private double[][] routeEditCoords = [];
    // Which point of the source route each one of them is; null before the
    // first poll.
    private int[]? _routeEditOrigins;
    private System.Threading.Timer? routeStatsTimer;
    // Per-row text of the edit panel's waypoint list: the source meta
    // mapped onto the live geometry, refreshed by the stats poll. Null
    // when the route carries no point names / descriptions.
    private string?[]? routeEditPointLabels;

    // --- Route Editing --------------------------------------------------

    private async Task StartRouteEdit()
    {
        // The Layers panel would cover the chart while the helm is asked, too.
        chartPanelOpen = false;
        if (!await EnterEditAsync()) return;
        // Prefilled instead of a placeholder: the helm sees the name before
        // the tap on Save, and can edit it in place.
        string name = DefaultRouteName();
        await OpenRouteEditAsync(new RouteEdit(name), name, []);
    }

    /// <summary>Today's date, which sorts the list by day, with a suffix when
    /// another route is called that. <paramref name="exceptId"/> is the route
    /// that gets the name.</summary>
    private string DefaultRouteName(string? exceptId = null) => UniqueRouteName.Suggest(
        $"Route {Time.GetLocalNow():yyyyMMdd}",
        availableRoutes.Where(r => r.Id != exceptId).Select(r => r.Name ?? ""));

    /// <summary>Opens <paramref name="edit"/> with these points; call it once
    /// <see cref="EnterEditAsync"/> has made room. False when the chart could
    /// not open the drawing, or the edit has ended meanwhile.</summary>
    private async Task<bool> OpenRouteEditAsync(RouteEdit edit, string name, double[][] coords)
    {
        chartPanelOpen = false;
        _routeEdit = edit;
        _routeEditHold = RouteDraftStore.Hold(edit.DraftId);
        routeEditName = name;
        routeEditCoords = coords;
        _routeEditOrigins = null;
        routeEditPointLabels = null;
        routeEditStats = RouteStats(coords);
        bool isOpen = await OpenDrawingAsync("route", () => ReferenceEquals(_routeEdit, edit), async () =>
        {
            // The active route's leg line and next waypoint would lie over the
            // drawing, and point at where they were before it. Only on the
            // chart: the course on the server stays as it is, and so does the
            // href the sync compares, or it would draw them again.
            if (IsActiveRoute(edit.RouteId))
            {
                await SetActiveOverlayHiddenAsync(true);
                if (!ReferenceEquals(_routeEdit, edit)) return;
            }
            if (coords.Length == 0) await _editJs!.StartRouteEditAsync();
            else await _editJs!.LoadRouteForEditAsync(coords);
        }, EndRouteEditAsync);
        if (!isOpen) return false;
        routeStatsTimer = new System.Threading.Timer(
            _ => _ = MirrorRouteAsync(), null,
            RouteStatsPollIntervalMs, RouteStatsPollIntervalMs);
        await MirrorRouteAsync();
        return ReferenceEquals(_routeEdit, edit);
    }

    /// <summary>Ends the open edit, which asks the helm when that loses
    /// something. False when it goes on.</summary>
    private async Task<bool> CancelRouteEdit()
    {
        if (_routeEdit is not { } edit) return true;
        if (!await MayEndEditAsync("route", RouteSaves, () => _routeEdit, MirrorRouteAsync,
                () => edit.IsUnsaved(routeEditName, routeEditCoords),
                () => $"{routeEditCoords.Length} waypoints")) return false;
        if (!ReferenceEquals(_routeEdit, edit)) return true;
        int discarded = edit.IsUnsaved(routeEditName, routeEditCoords) ? routeEditCoords.Length : 0;
        await EndRouteEditForGoodAsync(edit);
        // Shorter than the default: the helm just confirmed it.
        if (discarded > 0)
            Toasts.Show($"Route edit cancelled ({discarded} waypoints discarded)", ToastLevel.Info, durationSec: 2);
        return true;
    }

    /// <summary>Ends <paramref name="edit"/>, the open one, and drops its
    /// draft, which no start is to offer: held until it is gone.</summary>
    private async Task EndRouteEditForGoodAsync(RouteEdit edit)
    {
        using var held = RouteDraftStore.Hold(edit.DraftId);
        _routeEditsEnding++;
        try
        {
            await EndRouteEditAsync();
            if (!edit.HasDraft) return;
            edit.DraftDropped();
            await ClearRouteDraftAsync(edit.DraftId);
        }
        finally { _routeEditsEnding--; }
    }

    // How many edits are on their way out, drafts included.
    private int _routeEditsEnding;

    /// <summary>Drops the draft of an edit. Best effort: one that stays is
    /// offered once more, and the helm discards it then.</summary>
    private async Task ClearRouteDraftAsync(string? id)
    {
        try { await RouteDraftStore.ClearAsync(id); }
        catch (Exception ex) { Logger.LogHandledError("[route-edit] clearing a draft failed", ex); }
    }

    /// <summary>Ends the open route edit without a question: its drawing and
    /// panel go, and the active route is drawn again, which this
    /// does not wait for: another edit can start right away.</summary>
    private async Task EndRouteEditAsync()
    {
        if (_routeEdit is null) return;
        _routeEdit = null;
        _routeEditHold?.Dispose();
        routeEditCoords = [];
        _routeEditOrigins = null;
        routeEditPointLabels = null;
        routeStatsTimer?.Dispose();
        routeStatsTimer = null;
        try
        {
            if (_editJs is not null) await _editJs.StopRouteEditAsync();
        }
        catch (JSException ex) { Toasts.LogException(ex, "Close the route drawing"); }
        // Another edit can have started meanwhile, and keep it hidden. Before
        // the redraw: while it is hidden, the chart ignores the active route
        // it is given.
        if (!IsActiveRoute(_routeEdit?.RouteId))
        {
            try { await SetActiveOverlayHiddenAsync(false); }
            catch (JSException ex) { Toasts.LogException(ex, "Show the active route again"); }
        }
        _ = RedrawActiveRouteAsync();
    }

    /// <summary>Draws the active route as the sync has it: a change to its
    /// points reaches it through the store, with a draw of its own. Not
    /// while the page is still drawing its first resources, which such
    /// changes wait for: it is fetched then.</summary>
    private async Task RedrawActiveRouteAsync()
    {
        if (_activeRouteSync is null || Data.ActiveRouteHref is null) return;
        try
        {
            if (_resourceBootstrapDone.Task.IsCompleted) await _activeRouteSync.ResetAsync();
            else await _activeRouteSync.SyncAsync(Data, enabledRoutes, availableRoutes, force: true);
        }
        catch (JSDisconnectedException) { }
        // The next data tick draws what this did not get to.
        catch (Exception ex) { Logger.LogHandledError("[route-edit] redraw of the active route failed", ex); }
    }

    private bool IsActiveRoute(string? id) =>
        !string.IsNullOrEmpty(id) && Data.ActiveRouteHref?.EndsWith($"/{id}", StringComparison.Ordinal) == true;

    /// <summary>At the start of the page, offers every draft that is still
    /// kept, newest first: the save it was made for did not get through, or
    /// the page was closed before the answer. Restore opens it and leaves the
    /// older ones for next time, Discard goes on to the next, and Cancel (Esc,
    /// a tap beside it) keeps them all.</summary>
    private async Task MaybeShowRouteDraftRestoreAsync()
    {
        IReadOnlyList<RouteDraft> drafts;
        try { drafts = await RouteDraftStore.LoadAsync(); }
        catch (Exception) { return; }   // best-effort
        // Not on a page the helm has left, where nothing ends a restored edit.
        for (int i = drafts.Count - 1; i >= 0 && !_disposing; i--)
        {
            var draft = drafts[i];
            var choice = await Confirmations.ChooseAsync(RestoreQuestion(draft), ["Restore", "Discard"]);
            if (choice is not ("Restore" or "Discard")) return;
            // The question can stay open for long, and the other tabs of the
            // app ask it at their start too.
            using var taken = await RouteDraftStore.TakeAsync(draft);
            if (taken is null)
                Toasts.Info($"Route draft '{DraftLabel(draft)}' was opened, saved or discarded in another tab meanwhile");
            else if (choice == "Restore")
            {
                await RestoreRouteDraftAsync(draft);
                return;
            }
            else
            {
                await ClearRouteDraftAsync(draft.Id);
                Toasts.Info("Route draft discarded");
            }
        }
    }

    private static string DraftLabel(RouteDraft draft) =>
        string.IsNullOrWhiteSpace(draft.Name) ? "(unnamed)" : draft.Name;

    private string RestoreQuestion(RouteDraft draft)
    {
        // Format "from N min ago" so the helm has a sense of how
        // stale the work is. Falls back to a raw timestamp if the
        // saved-at parse fails - malformed but non-empty drafts
        // are still better than nothing.
        string when = "your last session";
        if (DateTime.TryParse(draft.SavedAtIso,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind,
            out var savedAt))
        {
            var ago = Time.GetUtcNow().UtcDateTime - savedAt;
            when = ago.TotalMinutes < 1 ? "less than a minute ago"
                : ago.TotalMinutes < 60 ? $"{(int)ago.TotalMinutes} min ago"
                : ago.TotalHours < 24 ? $"{(int)ago.TotalHours} h ago"
                : $"{(int)ago.TotalDays} d ago";
        }

        return $"Restore unsaved route '{DraftLabel(draft)}' "
            + $"({draft.Coords.Length} waypoints, {when})? "
            + "The server did not confirm its last save, so it may have it already";
    }

    private async Task RestoreRouteDraftAsync(RouteDraft draft)
    {
        if (!await EnterEditAsync()) return;
        // When the route it was an edit of is gone, its save says so.
        if (await OpenRouteEditAsync(new RouteEdit(draft), draft.Name ?? "", draft.Coords))
            Toasts.Success($"Restored route draft ({draft.Coords.Length} waypoints)");
    }

    /// <summary>JS-invokable entry point for the "Edit" button on the
    /// route popup (click on a route polyline -> Edit). Looks up the
    /// route by id and routes through the existing <see cref="EditRoute"/>
    /// flow so the popup path behaves identically to the Layers-panel
    /// Edit button.</summary>
    [JSInvokable]
    public async Task EditRouteById(string id)
    {
        var route = availableRoutes.FirstOrDefault(r => r.Id == id);
        if (route is null) { Toasts.Error("Route not found"); return; }
        await EditRoute(route);
    }

    private async Task EditRoute(SignalkRoute route)
    {
        // Now, not after the helm has given up another edit for it.
        if (!HasPointsToEdit(route, out _) || !await EnterEditAsync()) return;
        // Another client may have changed it while the helm was asked.
        route = ResourceStore.GetRoute(route.Id) ?? route;
        if (!HasPointsToEdit(route, out var coords)) return;
        int unreadable = route.Feature!.Geometry!.Coordinates is { ValueKind: JsonValueKind.Array } points
            ? points.GetArrayLength() - coords.Length
            : 0;
        if (unreadable > 0)
            Toasts.Warning($"Route '{RouteLabel(route)}' has {unreadable} invalid waypoint(s); they are left out and Save removes them");
        await OpenRouteEditAsync(new RouteEdit(route, coords, leavesOut: unreadable > 0), route.Name ?? "", coords);
    }

    /// <summary>Whether a route can be edited: an empty editor would read as
    /// "route lost". Tells the helm when not.</summary>
    /// <param name="route">The route.</param>
    /// <param name="coords">Its readable points in Leaflet order.</param>
    private bool HasPointsToEdit(SignalkRoute route, out double[][] coords)
    {
        coords = ParseRouteCoords(route);
        if (coords.Length >= 2) return true;
        Toasts.Error($"Route '{RouteLabel(route)}' has no readable geometry; can't edit it");
        return false;
    }

    private static string RouteLabel(SignalkRoute route) => string.IsNullOrEmpty(route.Name) ? route.Id : route.Name;

    private static string RouteStats(double[][] coords) =>
        $"{coords.Length} WP / {RouteProgress.TotalDistanceMeters(coords) / Format.MetersPerNm:F1} nm";

    /// <summary>Reads the drawing into the panel. False when it cannot be
    /// read, or its edit has ended. It keeps no draft: twice a second would be
    /// wasteful, and an edit the helm never tried to save would be offered at
    /// the next start.</summary>
    private async Task<bool> MirrorRouteAsync()
    {
        if (_editJs is null || _routeEdit is not { } edit) return false;
        RouteEditState? state;
        try { state = await _editJs.GetEditRouteStateAsync(); }
        catch (JSException) { return false; }   // the next poll reads it again
        if (state is null || !ReferenceEquals(_routeEdit, edit)) return false;
        bool isMoved = !StoredPoints.Same(state.Coords, routeEditCoords);
        bool isReordered = _routeEditOrigins is null || !state.Origins.AsSpan().SequenceEqual(_routeEditOrigins);
        if (!isMoved && !isReordered) return true;
        if (isMoved)
        {
            routeEditCoords = state.Coords;
            routeEditStats = RouteStats(state.Coords);
        }
        _routeEditOrigins = state.Origins;
        // The names of the source route's points follow them through the edit.
        routeEditPointLabels = edit.SourceMeta is { } meta
            && RoutePointLabels.Build(
                RoutePointMetaMerge.Apply(meta, state.Origins, state.Coords.Length), state.Coords.Length) is { } labels
            && RoutePointLabels.Any(labels)
                ? labels
                : null;
        await InvokeAsync(StateHasChanged);
        return true;
    }

    private Task RemoveRouteWaypoint(int index) =>
        ChangeDrawingAsync("route", js => js.RemoveRouteEditWaypointAsync(index), MirrorRouteAsync);

    /// <summary>Reverses the order of the waypoints.</summary>
    private Task ReverseEditRoute() =>
        ChangeDrawingAsync("route", static js => js.ReverseEditRouteAsync(), MirrorRouteAsync);

    // Save & Go is a save that starts the navigation afterwards. A copy is a
    // new route: the drawing lands beside the original, which stays as it is.
    private Task SaveRoute() => SaveRouteCore(activate: false);
    private Task SaveRouteAndGo() => SaveRouteCore(activate: true);
    private Task SaveRouteAsCopy() => SaveRouteCore(activate: false, asCopy: true);

    // The save under way, or the last one, is on the server; for what the
    // helm is told when it is given up.
    private bool _routeStored;

    private Task SaveRouteCore(bool activate, bool asCopy = false) => RouteSaves.RunAsync(ct =>
    {
        _routeStored = false;
        return SaveRouteCoreInner(activate, asCopy, ct);
    });

    // Only a save that succeeded ends the edit: after any other the drawing is
    // still there to correct or to save again, and Cancel is one tap away.
    private async Task SaveRouteCoreInner(bool activate, bool asCopy, CancellationToken ct)
    {
        if (_routeEdit is not { } edit) return;
        if (_editJs is null)
        {
            Toasts.Error(ChartNotReady);
            return;
        }
        // Of this edit, whatever is open once the drawing is read.
        string entered = routeEditName;
        string? existingId = asCopy ? null : edit.RouteId;
        var destination = CourseDestination;

        RouteEditState? drawn;
        try { drawn = await _editJs.GetEditRouteStateAsync(); }
        catch (JSException ex)
        {
            Toasts.LogException(ex, "Read route");
            return;
        }
        // Given up, or its edit was ended: there is nothing to save.
        if (ct.IsCancellationRequested || !ReferenceEquals(_routeEdit, edit)) return;
        if (drawn is null)
        {
            Toasts.Error("The drawing could not be read, so nothing was saved");
            return;
        }
        double[][] coords = drawn.Coords;
        if (coords.Length < 2)
        {
            Toasts.Warning("Add at least 2 waypoints before saving");
            return;
        }
        // A route that had no name keeps none.
        string name =
            string.IsNullOrWhiteSpace(entered) && (existingId is null || !edit.IsOpenedName(entered))
                ? DefaultRouteName(existingId ?? edit.NewId)
            : asCopy ? edit.CopyName(entered)
            : entered;
        // The names and descriptions of the points follow them through moves,
        // inserts, deletes and reverse.
        var pointMeta = RoutePointMetaMerge.Apply(edit.SourceMeta, drawn.Origins, coords.Length);
        var changes = existingId is null
            ? edit.NewRoute(name, coords, pointMeta)
            : edit.Changes(name, coords, pointMeta);
        if (changes.IsEmpty && !activate)
        {
            if (edit.PendingCopy is { } pending)
            {
                Toasts.Warning($"Nothing was changed on the route, but the copy '{pending}' got no answer and may not have been saved: Save copy again, or cancel");
                return;
            }
            Toasts.Info("Nothing was changed on the route");
            await EndRouteEditForGoodAsync(edit);
            return;
        }

        // Of its own, for it may end after the edit, when the helm left the
        // page and came back: a draft restored meanwhile would lose its place in
        // the store to the answer of this save.
        using var held = RouteDraftStore.Hold(edit.DraftId);
        RouteDraft? draft = null;
        if (!changes.IsEmpty)
        {
            await KeepDraftAsync();
            if (ct.IsCancellationRequested) return;
        }
        ResourceWriteResult<SignalkRoute> r;
        bool isOriginalLost = false;
        try
        {
            if (existingId is not null)
            {
                edit.Sending(changes);
                r = await ResourceStore.UpdateRouteAsync(existingId, changes, ct);
                // Now: the answer to an earlier copy can have come meanwhile.
                string? copy = edit.PendingCopy;
                edit.Answered(changes, r.Outcome);
                // The edit ends, or goes on as another new route.
                if (copy is not null && r.Outcome is (WriteOutcome.Stored or WriteOutcome.Gone))
                    Toasts.Warning($"The copy '{copy}' got no answer and may not have been saved: look for it in Layers");
            }
            else
            {
                r = await edit.SaveNewAsync(ResourceStore, changes, ReadOriginalAsync, KeepDraftAsync, ct);
                isOriginalLost = edit.IsOriginalLost;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Toasts.LogException(ex, "Save route");
            return;
        }
        if (!r.Success)
        {
            Toasts.Error((string.IsNullOrWhiteSpace(r.Error) ? "Failed to save route" : $"Failed to save route: {r.Error}")
                + (_disposing && edit.HasDraft
                    ? ". It is kept, and offered again the next time the chart opens"
                    : WhatNext(r.Outcome, edit)));
            return;
        }
        await FinishRouteSaveAsync();

        async Task KeepDraftAsync()
        {
            draft = edit.Draft(existingId, name, coords, pointMeta, changes, Time.GetUtcNow().UtcDateTime);
            await KeepRouteDraftAsync(edit, draft, ct);
        }

        // As the store has it, or else as the edit opened it, or else as the
        // server answers, which is asked only for the edit of a draft.
        async Task<ApiResult<SignalkRoute>?> ReadOriginalAsync()
        {
            if (edit.OriginalId is not { Length: > 0 } id) return null;
            if ((ResourceStore.GetRoute(id) ?? edit.Original) is { } known) return ApiResult<SignalkRoute>.Ok(known);
            return await RouteApi.GetAsync(id, ct);
        }

        async Task FinishRouteSaveAsync()
        {
            var route = r.Value;
            // The server answered after the save was given up: the helm went
            // on, and only learns that it is saved.
            bool isLate = ct.IsCancellationRequested;
            bool isDraftStored;
            if (isLate) isDraftStored = draft is not null && edit.StoredLate(draft, route.Id, asCopy);
            else
            {
                _routeStored = true;
                isDraftStored = edit.HasDraft;
                edit.Stored(route.Id, name, coords);
                if (ReferenceEquals(_routeEdit, edit) && routeEditName == entered) routeEditName = name;
            }
            if (isDraftStored) await ClearRouteDraftAsync(edit.DraftId);
            // The draft of a later save tells of the copy as one without an
            // answer.
            else if (isLate && asCopy && edit.KeptDraft is { } kept)
                await KeepRouteDraftAsync(edit, kept, CancellationToken.None);

            var points = ParseRouteCoords(route);
            Toasts.Success((isLate ? "The save that got no answer went through after all: route" : "Saved route")
                + $" '{RouteLabel(route)}' ({points.Length} waypoints)"
                + (_disposing && existingId is null ? "; switch it on in Layers" : ""));
            if (isOriginalLost)
                Toasts.Warning("The original route is gone, or cannot be read: its altitudes and other data are not in the saved one");
            // Before the edit closes, so that no former line is left on the
            // chart as the current one.
            await ShowSavedRouteAsync(route, isNew: existingId is null);
            string? goesOn = isLate ? null : await CloseSavedRouteEditAsync(edit, ct);

            if (activate && !isLate && goesOn is null && !StoredPoints.Same(points, coords))
                Toasts.Warning("Route saved, but navigation was not started: its waypoints were changed on another plotter. Look at them, and start it in Layers");
            // Not once the helm went on to something else: left the chart,
            // started another edit, or somebody set another course since the
            // tap.
            else if (activate && (goesOn is not null || ct.IsCancellationRequested || _disposing || ShapeEditing
                || CourseDestination != destination))
                Toasts.Warning(goesOn is null
                    ? "Route saved, but navigation was not started: start it in Layers"
                    : $"{goesOn}, and navigation was not started");
            else if (goesOn is not null) Toasts.Warning(goesOn);
            else if (activate) await StartSavedRouteAsync(route, ct);
        }
    }

    /// <summary>What the helm can do about a save that failed.</summary>
    private static string WhatNext(WriteOutcome outcome, RouteEdit edit) => outcome switch
    {
        // The same one: after Save copy, Save writes the original.
        WriteOutcome.Unknown => ". The same save again writes over it",
        WriteOutcome.Gone => ". Save again to store this drawing as a new route",
        WriteOutcome.Changed when edit.RouteId is null => ". Save again to store this drawing beside it",
        WriteOutcome.Changed => ". Save copy keeps yours",
        _ => "",
    };

    /// <summary>Keeps <paramref name="draft"/> until the server has the save.
    /// Best effort: without it the save goes on, and the helm is not offered
    /// the work at the next start.</summary>
    private async Task KeepRouteDraftAsync(RouteEdit edit, RouteDraft draft, CancellationToken ct)
    {
        try
        {
            await RouteDraftStore.SaveAsync(draft, ct);
            edit.DraftKept();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Logger.LogHandledError("[route-edit] keeping a draft failed", ex); }
    }

    /// <summary>Shows a route that was saved on the chart and in the lists,
    /// through the queue of the store's changes, where it is already. A new
    /// one is switched on.</summary>
    private async Task ShowSavedRouteAsync(SignalkRoute route, bool isNew)
    {
        // The next chart page draws it.
        if (_disposing) return;
        try
        {
            if (isNew)
            {
                enabledRoutes.Add(route.Id);
                await Settings.SetEnabledRoutesAsync(enabledRoutes);
                // It may have been taken from there before it was switched on.
                _routeChanges.Enqueue(route.Id);
            }
            // Until the page has drawn its first resources the queue waits.
            if (_resourceBootstrapDone.Task.IsCompleted) await _routeChanges.WhenIdleAsync();
        }
        catch (Exception ex)
        {
            Toasts.LogException(ex, "Display route");
        }
    }

    /// <summary>Ends <paramref name="edit"/>, which was just saved, if it is
    /// still the open one. Not when the helm changed the drawing meanwhile:
    /// the edit goes on then, and what to tell the helm is returned. Nor once
    /// the save was given up: the helm knows, and may be saving again.</summary>
    private async Task<string?> CloseSavedRouteEditAsync(RouteEdit edit, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !ReferenceEquals(_routeEdit, edit)) return null;
        bool isRead = await MirrorRouteAsync();
        if (ct.IsCancellationRequested || !ReferenceEquals(_routeEdit, edit)) return null;
        if (!isRead || edit.IsChanged(routeEditName, routeEditCoords)) return ChangedWhileSaving("route", isRead);
        await EndRouteEditAsync();
        return null;
    }

    /// <summary>Where the server steers: the active route, whatever leg it is
    /// on, or else the point.</summary>
    private (string? Route, double? Latitude, double? Longitude) CourseDestination =>
        Data.ActiveRouteHref is { } href
            ? (href, null, null)
            : (null, Data.CourseNextPointLatitude, Data.CourseNextPointLongitude);

    /// <summary>The second half of Save &amp; Go.</summary>
    private async Task StartSavedRouteAsync(SignalkRoute route, CancellationToken ct)
    {
        try
        {
            var started = await SetOwnCourseAsync(() => CourseApi.SetActiveRouteAsync(route.Id, ct: ct));
            if (started.Success) Toasts.Success($"Navigating route '{RouteLabel(route)}'");
            else Toasts.Error($"Route saved but couldn't start navigation: {started.Error ?? "tap the route in Layers to activate"}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Toasts.LogException(ex, "Route saved, but start navigation");
        }
    }
}
