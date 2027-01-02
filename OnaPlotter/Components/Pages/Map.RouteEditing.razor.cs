using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Services.Map;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.Routes;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// Map-page partial: the edit of a route. It starts with
/// <see cref="StartRouteEdit"/> (a new one, from the Add menu),
/// <see cref="EditRoute"/> (Layers panel, popup) or
/// <see cref="RestoreRouteDraftAsync"/>, all through
/// <see cref="OpenRouteEdit"/>, and ends with a save that got through or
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
    private string routeEditStats = "";
    // The drawing as the panel shows it.
    private double[][] routeEditCoords = [];
    // Which point of the source route each one of them is; null before the
    // first read.
    private int[]? _routeEditOrigins;
    private bool _routeEditCanUndo;
    // Their names and descriptions; null when the source route has none.
    private RoutePointMeta?[]? _routeEditPointMeta;
    // The same as the per-row text of the edit panel's waypoint list; null
    // when none of them has any.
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
        OpenRouteEdit(new RouteEdit(name), name, []);
    }

    /// <summary>Today's date, which sorts the list by day, with a suffix when
    /// another route is called that. <paramref name="exceptId"/> is the route
    /// that gets the name.</summary>
    private string DefaultRouteName(string? exceptId = null) => UniqueRouteName.Suggest(
        $"Route {Time.GetLocalNow():yyyyMMdd}",
        _routes.Items.Where(r => r.Id != exceptId).Select(r => r.Name ?? ""));

    /// <summary>Opens <paramref name="edit"/> with these points; call it once
    /// <see cref="EnterEditAsync"/> has made room. False when the chart could
    /// not open the drawing.</summary>
    private bool OpenRouteEdit(RouteEdit edit, string name, double[][] coords)
    {
        chartPanelOpen = false;
        _routeEdit = edit;
        _routeEditHold = RouteDraftStore.Hold(edit.DraftId);
        routeEditName = name;
        routeEditCoords = coords;
        _routeEditOrigins = null;
        _routeEditCanUndo = false;
        _routeEditPointMeta = edit.SourceMeta;
        routeEditPointLabels = null;
        routeEditStats = RouteStats(coords);
        return OpenDrawing("route", () =>
        {
            // The active route's leg line and next waypoint would lie over the
            // drawing, and point at where they were before it. Only on the
            // chart: the course on the server stays as it is, and so does the
            // href the sync compares, or it would draw them again.
            if (IsActiveRoute(edit.RouteId)) Layers.Routes.SetActiveOverlayHidden(true);
            if (coords.Length == 0) Layers.Edit.StartRouteEdit();
            else Layers.Edit.LoadRouteForEdit(coords);
        }, EndRouteEdit);
    }

    /// <summary>Ends the open edit, which asks the helm when that loses
    /// something. False when it goes on.</summary>
    private async Task<bool> CancelRouteEdit(RouteEdit edit)
    {
        if (!await MayEndEditAsync("route", RouteSaves, edit, () => _routeEdit,
                () => IsUnsaved(edit),
                () => $"{routeEditCoords.Length} waypoints")) return false;
        if (!ReferenceEquals(_routeEdit, edit)) return true;
        int discarded = IsUnsaved(edit) ? routeEditCoords.Length : 0;
        await EndRouteEditForGoodAsync(edit);
        // Shorter than the default: the helm just confirmed it.
        if (discarded > 0)
            Toasts.Show($"Route edit cancelled ({discarded} waypoints discarded)", ToastLevel.Info, durationSec: 2);
        return true;
    }

    /// <summary>Whether ending <paramref name="edit"/>, the open one, loses
    /// something, as of the last read of the drawing.</summary>
    private bool IsUnsaved(RouteEdit edit) => edit.IsUnsaved(routeEditName, routeEditCoords, _routeEditPointMeta);

    /// <summary>Ends <paramref name="edit"/>, the open one, and drops its
    /// draft, which no start is to offer: held until it is gone.</summary>
    private async Task EndRouteEditForGoodAsync(RouteEdit edit)
    {
        using var held = RouteDraftStore.Hold(edit.DraftId);
        EndRouteEdit();
        if (!edit.HasDraft) return;
        edit.DraftDropped();
        await ClearRouteDraftAsync(edit.DraftId);
    }

    /// <summary>Drops the draft of an edit. Best effort: one that stays is
    /// offered once more, and the helm discards it then.</summary>
    private async Task ClearRouteDraftAsync(string? id)
    {
        try { await RouteDraftStore.ClearAsync(id); }
        catch (Exception ex) { Logger.LogHandledError("[route-edit] clearing a draft failed", ex); }
    }

    /// <summary>Ends the open route edit without a question: its drawing and
    /// panel go, and the active route is drawn again, which this does not
    /// wait for: another edit can start right away.</summary>
    private void EndRouteEdit()
    {
        _routeEdit = null;
        _routeEditHold!.Dispose();
        routeEditCoords = [];
        _routeEditOrigins = null;
        _routeEditPointMeta = null;
        routeEditPointLabels = null;
        Attempt("Close the route drawing", () =>
        {
            StopFollowingDrawing();
            Layers.Edit.StopRouteEdit();
        });
        // Before the redraw: while it is hidden, the chart ignores the active
        // route it is given.
        Attempt("Show the active route again", () => Layers.Routes.SetActiveOverlayHidden(false));
        _ = RedrawActiveRouteAsync();
        // Now: what comes after an edit can wait long for the server or the
        // storage, and the panel would offer to save what has ended.
        StateHasChanged();
    }

    /// <summary>Draws the active route as the sync has it: a change to its
    /// points reaches it through the store, with a draw of its own. Not
    /// while the page is still drawing its first resources, which such
    /// changes wait for: it is fetched then.</summary>
    private async Task RedrawActiveRouteAsync()
    {
        if (Data.ActiveRouteHref is null) return;
        try
        {
            if (_resourceBootstrapDone.Task.IsCompleted) _live!.ActiveRoute.Redraw();
            else await _live!.ActiveRoute.SyncAsync(Data, EnabledRoutes, _routes.Items, force: true);
        }
        // The next data tick draws what this did not get to.
        catch (Exception ex) { Logger.LogHandledError("[route-edit] redraw of the active route failed", ex); }
    }

    private bool IsActiveRoute(string? id) =>
        !string.IsNullOrEmpty(id) && Data.ActiveRouteHref is { } href
        && SignalKUrls.ExtractRouteId(href) == id;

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
            var choice = await Confirmations.ChooseAsync(RestoreQuestion(draft), ["Discard", "Restore"], destructive: "Discard");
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
        if (OpenRouteEdit(new RouteEdit(draft), draft.Name ?? "", draft.Coords))
            Toasts.Success($"Restored route draft ({draft.Coords.Length} waypoints)");
    }

    /// <summary>Entry point for the "Edit" button on the
    /// route popup (click on a route polyline -> Edit). Looks up the
    /// route by id and routes through the existing <see cref="EditRoute"/>
    /// flow so the popup path behaves identically to the Layers-panel
    /// Edit button.</summary>
    public Task EditRouteById(string id) => WithAsync(ResourceKind.Route, ResourceStore.GetRoute(id), EditRoute);

    private async Task EditRoute(SignalkRoute route)
    {
        // Now, not after the helm has given up another edit for it.
        if (!HasPointsToEdit(route, out _) || !await EnterEditAsync()) return;
        // Another client may have changed it while the helm was asked.
        route = ResourceStore.GetRoute(route.Id) ?? route;
        if (!HasPointsToEdit(route, out var coords)) return;
        int unreadable = route.Feature!.Geometry!.Coordinates.GetArrayLength() - coords.Length;
        if (unreadable > 0)
            Toasts.Warning($"Route '{RouteLabel(route)}' has {unreadable} invalid waypoint(s); they are left out and Save removes them");
        OpenRouteEdit(new RouteEdit(route, coords, leavesOut: unreadable > 0), route.Name ?? "", coords);
    }

    /// <summary>Whether a route can be edited: an empty editor would read as
    /// "route lost". Tells the helm when not.</summary>
    /// <param name="route">The route.</param>
    /// <param name="coords">Its readable points, each <c>[lat, lon]</c>.</param>
    private bool HasPointsToEdit(SignalkRoute route, out double[][] coords)
    {
        coords = SavedRoutePoints.ReadablePoints(route);
        if (coords.Length >= 2) return true;
        Toasts.Error($"Route '{RouteLabel(route)}' has no readable geometry; can't edit it");
        return false;
    }

    private static string RouteLabel(SignalkRoute route) => ShortId.NameOr(route.Name, route.Id);

    private string RouteStats(double[][] coords) =>
        $"{coords.Length} WP / {Units.Distance.Text(RouteProgress.TotalDistanceMeters(coords))} {Units.Distance.Symbol}";

    /// <summary>Reads the drawing into the panel. It keeps no draft: that
    /// would be a write for every move of a waypoint, and an edit the helm
    /// never tried to save would be offered at the next start.</summary>
    private void MirrorRoute(RouteEdit edit)
    {
        if (Layers.Edit.GetEditRouteState() is not { } state) return;
        bool isMoved = !StoredPoints.Same(state.Coords, routeEditCoords);
        bool isReordered = _routeEditOrigins is null || !state.Origins.AsSpan().SequenceEqual(_routeEditOrigins);
        if (!isMoved && !isReordered && state.CanUndo == _routeEditCanUndo) return;
        _routeEditCanUndo = state.CanUndo;
        if (isMoved)
        {
            routeEditCoords = state.Coords;
            routeEditStats = RouteStats(state.Coords);
        }
        _routeEditOrigins = state.Origins;
        _routeEditPointMeta = PointMetaOf(edit, state);
        routeEditPointLabels = _routeEditPointMeta is { } meta
            && RoutePointLabels.Build(meta, state.Coords.Length) is var labels
            && RoutePointLabels.Any(labels)
                ? labels
                : null;
        StateHasChanged();
    }

    /// <summary>The names and descriptions of the drawn points: those of the
    /// source route follow its points through moves, inserts, deletes and
    /// reverse.</summary>
    private static RoutePointMeta?[]? PointMetaOf(RouteEdit edit, RouteEditState drawn) =>
        RoutePointMetaMerge.Apply(edit.SourceMeta, drawn.Origins, drawn.Coords.Length);

    private void RemoveRouteWaypoint(int index) => ChangeDrawing(edit => edit.RemoveRouteEditWaypoint(index));

    /// <summary>Reverses the order of the waypoints.</summary>
    private void ReverseEditRoute() => ChangeDrawing(static edit => edit.ReverseEditRoute());

    /// <summary>Takes the last change of the drawing back.</summary>
    private void UndoRouteEdit() => ChangeDrawing(static edit => edit.UndoRouteEdit());

    // Save & navigate is a save that starts the navigation afterwards. A copy is a
    // new route: the drawing lands beside the original, which stays as it is.
    private Task SaveRoute() => SaveRouteCore(activate: false);
    private Task SaveRouteAndNavigate() => SaveRouteCore(activate: true);
    private Task SaveRouteAsCopy() => SaveRouteCore(activate: false, asCopy: true);

    // The save under way, or the last one, is on the server; for what the
    // helm is told when it is given up.
    private bool _routeStored;

    private async Task SaveRouteCore(bool activate, bool asCopy = false)
    {
        SignalkRoute? toStart = null;
        await RouteSaves.RunAsync(async ct =>
        {
            _routeStored = false;
            toStart = await SaveRouteCoreInner(activate, asCopy, ct);
        });
        // Outside of the save, which is given up after a while: the helm may
        // be asked first, for as long as that takes.
        if (toStart is not null) await StartSavedRouteAsync(toStart);
    }

    /// <summary>One save, from the tap to its answer. The edit may have gone on
    /// meanwhile, and another one may be open.</summary>
    /// <param name="Edit">The edit it is of.</param>
    /// <param name="ExistingId">The route it writes over; null when it makes a
    /// new one.</param>
    /// <param name="EnteredName">The name as the panel had it.</param>
    /// <param name="Name">The name it writes.</param>
    /// <param name="Coords">The points, <c>[lat, lon]</c> each.</param>
    /// <param name="PointMeta">Their names and descriptions.</param>
    /// <param name="Changes">What it writes.</param>
    /// <param name="AsCopy">Whether it was Save copy.</param>
    /// <param name="Activate">Whether the navigation starts afterwards.</param>
    /// <param name="Destination">Where the server steered at the tap.</param>
    private sealed record RouteSave(RouteEdit Edit, string? ExistingId, string EnteredName, string Name,
        double[][] Coords, RoutePointMeta?[]? PointMeta, RouteChanges Changes, bool AsCopy, bool Activate,
        (string? Route, double? Latitude, double? Longitude) Destination)
    {
        /// <summary>Its draft, once there is something to keep.</summary>
        public RouteDraft? Draft { get; set; }
    }

    // Only a save that succeeded ends the edit: after any other the drawing is
    // still there to correct or to save again, and Cancel is one tap away.
    /// <returns>The route to start, for Save &amp; navigate; null for none.</returns>
    private async Task<SignalkRoute?> SaveRouteCoreInner(bool activate, bool asCopy, CancellationToken ct)
    {
        if (ReadRouteSave(activate, asCopy) is not { } save) return null;
        var edit = save.Edit;
        if (save.Changes.IsEmpty && !activate)
        {
            await EndUnchangedRouteEditAsync(edit);
            return null;
        }

        // Of its own, for it may end after the edit, when the helm left the
        // page and came back: a draft restored meanwhile would lose its place in
        // the store to the answer of this save.
        using var held = RouteDraftStore.Hold(edit.DraftId);
        if (!save.Changes.IsEmpty)
        {
            await KeepDraftAsync(save, ct);
            if (ct.IsCancellationRequested) return null;
        }
        ResourceWriteResult<SignalkRoute> r;
        try
        {
            r = save.ExistingId is { } existingId
                ? await WriteOverRouteAsync(existingId, save, ct)
                : await edit.SaveNewAsync(ResourceStore, save.Changes,
                    () => ReadOriginalAsync(edit, ct), () => KeepDraftAsync(save, ct), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Toasts.LogException(ex, "Save route");
            return null;
        }
        if (!r.Success)
        {
            Toasts.Error($"Failed to save route: {r.Error}"
                + (_disposing && edit.HasDraft
                    ? ". It is kept, and offered again the next time the chart opens"
                    : WhatNext(r.Outcome, edit)));
            return null;
        }
        return await FinishRouteSaveAsync(save, r.Value, ct);
    }

    /// <summary>What a save of the open edit has to write now; null, and the
    /// helm is told why, when it cannot be saved.</summary>
    private RouteSave? ReadRouteSave(bool activate, bool asCopy)
    {
        // Only the panel saves, which is there while an edit is open.
        var edit = _routeEdit!;
        if (Layers.Edit.GetEditRouteState() is not { } drawn)
        {
            Toasts.Error(DrawingUnread);
            return null;
        }
        double[][] coords = drawn.Coords;
        if (coords.Length < 2)
        {
            Toasts.Warning("Add at least 2 waypoints before saving");
            return null;
        }
        string? existingId = asCopy ? null : edit.RouteId;
        string name = edit.NameToSave(routeEditName, asCopy, DefaultRouteName);
        var pointMeta = PointMetaOf(edit, drawn);
        var changes = existingId is null
            ? edit.NewRoute(name, coords, pointMeta)
            : edit.Changes(name, coords, pointMeta);
        return new(edit, existingId, routeEditName, name, coords, pointMeta, changes, asCopy, activate, CourseDestination);
    }

    private async Task EndUnchangedRouteEditAsync(RouteEdit edit)
    {
        if (edit.PendingCopy is { } pending)
        {
            Toasts.Warning($"Nothing was changed on the route, but the copy '{pending}' got no answer and may not have been saved: Save copy again, or cancel");
            return;
        }
        Toasts.Info("Nothing was changed on the route");
        await EndRouteEditForGoodAsync(edit);
    }

    private async Task<ResourceWriteResult<SignalkRoute>> WriteOverRouteAsync(string id, RouteSave save, CancellationToken ct)
    {
        var edit = save.Edit;
        edit.Sending(save.Changes);
        var r = await ResourceStore.UpdateRouteAsync(id, save.Changes, ct);
        // Now: the answer to an earlier copy can have come meanwhile.
        string? copy = edit.PendingCopy;
        edit.Answered(save.Changes, r.Outcome);
        // The edit ends, or goes on as another new route.
        if (copy is not null && r.Outcome is (WriteOutcome.Stored or WriteOutcome.Gone))
            Toasts.Warning($"The copy '{copy}' got no answer and may not have been saved: look for it in Layers");
        return r;
    }

    /// <summary>The route a new one is a copy of, as the store has it, or else
    /// as the edit opened it, or else as the server answers, which is asked only
    /// for the edit of a draft. Null for a copy of none.</summary>
    private async Task<ApiResult<SignalkRoute>?> ReadOriginalAsync(RouteEdit edit, CancellationToken ct)
    {
        if (edit.OriginalId is not { Length: > 0 } id) return null;
        if ((ResourceStore.GetRoute(id) ?? edit.Original) is { } known) return ApiResult<SignalkRoute>.Ok(known);
        return await RouteApi.GetAsync(id, ct);
    }

    private Task KeepDraftAsync(RouteSave save, CancellationToken ct)
    {
        save.Draft = save.Edit.Draft(save.ExistingId, save.Name, save.Coords, save.PointMeta, save.Changes,
            Time.GetUtcNow().UtcDateTime);
        return KeepRouteDraftAsync(save.Edit, save.Draft, ct);
    }

    /// <summary>The server has <paramref name="save"/> as
    /// <paramref name="route"/>: tells the helm, shows the route, and ends the
    /// edit.</summary>
    /// <returns>The route, if the navigation is to start and nothing speaks
    /// against it; else null.</returns>
    private async Task<SignalkRoute?> FinishRouteSaveAsync(RouteSave save, SignalkRoute route, CancellationToken ct)
    {
        var edit = save.Edit;
        bool isNew = save.ExistingId is null;
        // Before the edit takes the save over, and forgets it.
        bool isOriginalLost = isNew && edit.IsOriginalLost;
        // The server answered after the save was given up: the helm went
        // on, and only learns that it is saved.
        bool isLate = ct.IsCancellationRequested;
        bool isDraftStored;
        if (isLate) isDraftStored = save.Draft is { } draft && edit.StoredLate(draft, route.Id, save.AsCopy);
        else
        {
            _routeStored = true;
            isDraftStored = edit.HasDraft;
            edit.Stored(route.Id, save.Name, save.Coords, save.PointMeta);
            if (ReferenceEquals(_routeEdit, edit) && routeEditName == save.EnteredName) routeEditName = save.Name;
        }
        if (isDraftStored) await ClearRouteDraftAsync(edit.DraftId);
        // The draft of a later save tells of the copy as one without an
        // answer.
        else if (isLate && save.AsCopy && edit.KeptDraft is { } kept)
            await KeepRouteDraftAsync(edit, kept, CancellationToken.None);

        var points = SavedRoutePoints.ReadablePoints(route);
        Toasts.Success((isLate ? "The save that got no answer went through after all: route" : "Saved route")
            + $" '{RouteLabel(route)}' ({points.Length} waypoints)"
            + (_disposing && isNew ? "; switch it on in Layers" : ""));
        if (isOriginalLost)
            Toasts.Warning("The original route is gone, or cannot be read: its altitudes and other data are not in the saved one");
        // Before the edit closes, so that no former line is left on the
        // chart as the current one.
        await ShowSavedRouteAsync(route, isNew);
        string? goesOn = CloseSavedRouteEdit(edit, ct);

        if (save.Activate && !isLate && goesOn is null && !StoredPoints.Same(points, save.Coords))
            Toasts.Warning("Route saved, but navigation was not started: its waypoints were changed on another plotter. Look at them, and tap Navigate on it in Layers");
        // Not once the helm went on to something else: left the chart,
        // started another edit, or somebody set another course since the
        // tap.
        else if (save.Activate && (goesOn is not null || ct.IsCancellationRequested || _disposing || ShapeEditing
            || CourseDestination != save.Destination))
            Toasts.Warning(goesOn is null
                ? "Route saved, but navigation was not started: tap Navigate on it in Layers"
                : $"{goesOn}, and navigation was not started");
        else if (goesOn is not null) Toasts.Warning(goesOn);
        else if (save.Activate) return route;
        return null;
    }

    /// <summary>What the helm can do about a save that failed.</summary>
    private static string WhatNext(WriteOutcome outcome, RouteEdit edit) => outcome switch
    {
        // The same one: after Save copy, Save writes the original.
        WriteOutcome.Unknown => ". The same save again writes over it",
        WriteOutcome.Gone => ". Save again to store this drawing as a new route",
        WriteOutcome.Changed when edit.RouteId is null => ". Save again to store this drawing beside it",
        WriteOutcome.Changed => ". Save copy keeps yours",
        WriteOutcome.Stored or WriteOutcome.Refused => "",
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
                await _live!.SavedRoutes.EnableAsync(route.Id);
                // It may have been taken from there before it was switched on.
                _routes.Changed(route.Id);
            }
            // Until the page has drawn its first resources the change waits.
            if (_resourceBootstrapDone.Task.IsCompleted) await _routes.WhenChangedAsync();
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
    private string? CloseSavedRouteEdit(RouteEdit edit, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !ReferenceEquals(_routeEdit, edit)) return null;
        MirrorRoute(edit);
        if (edit.IsChanged(routeEditName, routeEditCoords, _routeEditPointMeta)) return ChangedWhileSaving("route");
        EndRouteEdit();
        return null;
    }

    /// <summary>Where the server steers: the active route, whatever leg it is
    /// on, or else the point.</summary>
    private (string? Route, double? Latitude, double? Longitude) CourseDestination =>
        Data.ActiveRouteHref is { } href
            ? (href, null, null)
            : (null, Data.CourseNextPointLatitude, Data.CourseNextPointLongitude);

    /// <summary>The second half of Save &amp; navigate: asks before it replaces
    /// another course, as every start, and starts the saved route.</summary>
    private async Task StartSavedRouteAsync(SignalkRoute route)
    {
        if (await MayReplaceCourseAsync(RouteLabel(route), isThereAlready: IsActiveRoute(route.Id)) is not { } replaced) return;
        await RouteSaves.RunAsync(ct => StartSavedRouteAsync(route, replaced, ct));
    }

    private async Task StartSavedRouteAsync(SignalkRoute route, SeenLeg replaced, CancellationToken ct)
    {
        try
        {
            var started = await StopFlow.SupersedeWithStartAsync(
                () => RouteRequests.StartAsync(route.Id, SavedRoutePoints.PointsOf(route), 0, replaced, ct));
            if (!started.Course.Success)
                Toasts.Error($"Route saved but couldn't start navigation: {started.Course.Error ?? "tap Navigate on the route in Layers"}");
            // Given up, the helm was told to look whether navigation started.
            else if (!ct.IsCancellationRequested) await AfterRouteStartAsync(started, RouteLabel(route), 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Toasts.LogException(ex, "Route saved, but start navigation");
        }
    }
}
