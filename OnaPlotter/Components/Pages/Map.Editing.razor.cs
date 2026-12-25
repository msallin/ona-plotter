using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using OnaPlotter.Services;
using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// What the two edits of the Map page, of a route
/// (<c>Map.RouteEditing.razor.cs</c>) and of a polygon region
/// (<c>Map.PolygonEditing.razor.cs</c>), have in common:
///
/// <list type="bullet">
///   <item><see cref="EnterEditAsync"/>: one edit at a time.</item>
///   <item><see cref="OpenDrawingAsync"/>: an edit whose drawing the chart
///     cannot open does not stay.</item>
///   <item><see cref="MayEndEditAsync"/>: none is lost without a
///     question.</item>
///   <item><see cref="ConfirmLeavingEditAsync"/>: neither by leaving the page
///     (the <c>NavigationLock</c> in the page's markup, which has the browser
///     ask before it closes or reloads the tab).</item>
///   <item><see cref="RouteSaves"/> / <see cref="RegionSaves"/>: the
///     guards on the Save buttons. Without them a double-tap posts two
///     identical routes and activates both.</item>
/// </list>
/// </summary>
public partial class Map
{
    private const string ChartNotReady = "The chart is not ready yet; try again in a moment";

    private const string DrawingUnread = "The drawing could not be read, so nothing was saved";

    // Without a first frame the helm has nothing to draw on. A chart that
    // failed after one still takes and keeps what an edit draws.
    private bool IsChartUnstarted => _engineHealth is { HasFailed: true, HasDrawnFirstFrame: false };

    /// <summary>A route or region is being drawn or edited (the HUD
    /// steps aside; the anchor panel is not shape editing).</summary>
    private bool ShapeEditing => routeEditMode || polygonEditMode;

    private SaveGuard? _routeSaves, _regionSaves;

    private SaveGuard RouteSaves => _routeSaves ??= NewSaveGuard(() => _routeStored
        ? "The route is saved, but what follows the save got no answer: check on the chart that it is shown, and whether navigation started"
        : "No answer to the save of the route. It may have been saved; the same save again writes over it");

    private SaveGuard RegionSaves => _regionSaves ??= NewSaveGuard(() =>
        "No answer to the save of the region. It may have been saved; saving again writes over it");

    private SaveGuard NewSaveGuard(Func<string> givenUp) =>
        new(Time, Logger, () => Toasts.Warning(givenUp()), () => _ = InvokeAsync(StateHasChanged));

    /// <summary>Whether leaving the page now loses something of the open edit,
    /// or may: what its save becomes is not known yet. As of the last
    /// read of the drawing into the page.</summary>
    private bool IsEditAtRisk =>
        RouteSaves.InFlight || RegionSaves.InFlight
        || _routeEdit?.IsUnsaved(routeEditName, routeEditCoords) == true
        || _regionEdit?.IsUnsaved(polygonEditName, polygonEditIsHazard, polygonEditCoords) == true;

    /// <summary>Makes room for an edit to start: ends the one that is open,
    /// asking first when that loses something. False when the helm keeps it,
    /// while it is being saved, before the chart is there or when it did not
    /// start, and once the page is left: nothing would end an edit there. When
    /// it returns true none is open, and none can have been started before the
    /// caller goes on.</summary>
    private async Task<bool> EnterEditAsync()
    {
        if (_editJs is null)
        {
            Toasts.Error(ChartNotReady);
            return false;
        }
        if (IsChartUnstarted)
        {
            Toasts.Error("The chart did not start, so nothing can be drawn on it. Reload the page to try again");
            return false;
        }
        // Either menu can be what the edit was started from, and would float
        // over its panel.
        fabMenuOpen = false;
        contextMenuVisible = false;
        await _anchor.SuspendAsync();
        return await EndOpenEditsAsync() && !_disposing;
    }

    private async Task<bool> EndOpenEditsAsync()
    {
        while (ShapeEditing)
            if (!await (polygonEditMode ? CancelPolygonEdit() : CancelRouteEdit())) return false;
        return true;
    }

    /// <summary>Has the chart open the drawing of an edit, whose panel follows
    /// it from then on. False when it could not, which ends the edit and tells
    /// the helm, or when the edit was ended meanwhile.</summary>
    /// <param name="what">"route" or "region".</param>
    /// <param name="isOpen">Whether the edit is the open one.</param>
    /// <param name="open">Opens the drawing.</param>
    /// <param name="end">Ends the edit.</param>
    private async Task<bool> OpenDrawingAsync(string what, Func<bool> isOpen, Func<Task> open, Func<Task> end)
    {
        try
        {
            await open();
        }
        catch (Exception ex)
        {
            Toasts.LogException(ex, $"Open the {what} drawing");
            if (isOpen()) await end();
            return false;
        }
        if (!isOpen()) return false;
        _editJs!.DrawingChanged += _drawingThrottle.Request;
        await MirrorDrawingAsync();
        return isOpen();
    }

    /// <summary>For the end of an edit, and of the page.</summary>
    private void StopFollowingDrawing()
    {
        if (_editJs is not null) _editJs.DrawingChanged -= _drawingThrottle.Request;
    }

    /// <summary>A drag changes the drawing in every frame, and rendering the
    /// page that often slows the drag down on a tablet. The panel gets the
    /// first change at once and the last one always.</summary>
    private RenderThrottle? _drawingThrottleInstance;
    private RenderThrottle _drawingThrottle =>
        _drawingThrottleInstance ??= new RenderThrottle(TimeSpan.FromMilliseconds(150), HandleDrawingChanged, Time);

    private void HandleDrawingChanged() => _ = RunOnPageAsync(async () =>
    {
        // The chart can be within a frame.
        await Task.Yield();
        await MirrorDrawingAsync();
    });

    /// <summary>Reads the drawing of the open edit into its panel.</summary>
    private Task MirrorDrawingAsync() => polygonEditMode ? MirrorRegionAsync() : MirrorRouteAsync();

    /// <summary>Changes the open drawing from its panel, which shows the
    /// result at once.</summary>
    /// <param name="what">"route" or "region".</param>
    /// <param name="change">The change.</param>
    private async Task ChangeDrawingAsync(string what, Func<IMapEditJs, Task> change)
    {
        if (_editJs is null) return;
        try { await change(_editJs); }
        catch (JSException ex) { Toasts.LogException(ex, $"Change the {what} drawing"); }
        await MirrorDrawingAsync();
    }

    /// <summary>Whether the open edit can end; asks the helm when that loses
    /// something. False while it is being saved: what becomes of it is not in
    /// the helm's hand until the server has answered.</summary>
    /// <param name="what">"route" or "region".</param>
    /// <param name="saves">The guard of its Save button.</param>
    /// <param name="opened">The edit that is open.</param>
    /// <param name="isUnsaved">Whether ending it loses something.</param>
    /// <param name="points">What is drawn, for the question.</param>
    private async Task<bool> MayEndEditAsync(string what, SaveGuard saves, Func<object?> opened,
        Func<bool> isUnsaved, Func<string> points)
    {
        if (opened() is not { } edit) return true;
        if (IsBeingSaved()) return false;
        // What the helm drew since the page last read the drawing.
        await MirrorDrawingAsync();
        if (!ReferenceEquals(opened(), edit)) return opened() is null;
        if (IsBeingSaved()) return false;
        // Only when something is lost: a question without a reason leads to
        // answers without a thought.
        if (!isUnsaved()) return true;
        // Verbs of their own, for the bar has a "Cancel" already.
        bool ok = await Confirmations.ConfirmAsync(
            $"Discard {what} in progress ({points()})?",
            confirmLabel: "Discard",
            cancelLabel: "Keep editing");
        // While the question was open it may have been saved, and be still
        // open for what was changed since.
        return ok && !saves.InFlight && (opened() is null || ReferenceEquals(opened(), edit));

        bool IsBeingSaved()
        {
            if (saves.InFlight) Toasts.Info($"The {what} is still being saved");
            return saves.InFlight;
        }
    }

    /// <summary>Asks before a move to another page of the app loses the open
    /// edit.</summary>
    private async Task ConfirmLeavingEditAsync(LocationChangingContext context)
    {
        await MirrorDrawingAsync();
        if (!ShapeEditing || !IsEditAtRisk) return;
        string question =
            _routeEdit is { HasDraft: true }
                ? "The route is not on the server yet. Leave? It is kept as you last saved it, and offered again with the chart"
            : RouteSaves.InFlight || RegionSaves.InFlight
                ? $"The {(polygonEditMode ? "region" : "route")} is still being saved. Leave? If the save fails, your changes are lost"
            : "You have an unsaved edit. Leave and discard it?";
        if (!await Confirmations.ConfirmAsync(question)) context.PreventNavigation();
    }

    /// <summary>For an edit that stays open after its save, for the chart and
    /// the panel took changes while it was under way.</summary>
    /// <param name="what">"route" or "region".</param>
    private static string ChangedWhileSaving(string what) =>
        $"What you changed while the {what} was being saved is not saved yet";
}
