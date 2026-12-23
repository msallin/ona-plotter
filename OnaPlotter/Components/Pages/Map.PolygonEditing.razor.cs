using Microsoft.JSInterop;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// Map-page partial: the edit of a polygon region. It starts with
/// <see cref="StartPolygonEdit"/> (a new one, from the Add menu) or
/// <see cref="EditRegion"/>, and ends with a save that got through or
/// <see cref="CancelPolygonEdit"/>. What a save writes decides
/// <see cref="RegionEditSession"/>; what it shares with the edit of a route is
/// in <c>Map.Editing.razor.cs</c>.
/// </summary>
public partial class Map
{
    // ---- Polygon editing state -----------------------------------------
    private string polygonEditName = "";
    private string polygonEditStats = "0 vertices";
    // The drawing as of the last stats poll.
    private double[][] polygonEditCoords = [];
    private System.Threading.Timer? polygonStatsTimer;
    // What is being drawn; null while nothing is. Decides whether Save creates
    // a region or edits one, and which.
    private RegionEditSession? _regionEdit;
    private bool polygonEditMode => _regionEdit is not null;
    // Hazard flag carried through edit -> save. New regions start
    // false (decorative); edit flows seed from the existing region's
    // IsHazard so a re-save preserves the flag without forcing the
    // helm to re-tick it. Bound to the panel's `IsHazard` parameter.
    private bool polygonEditIsHazard;

    /// <summary>Starts the drawing of <paramref name="region"/>; its name and
    /// hazard flag can still be changed in the bar. Call it once
    /// <see cref="EnterEditAsync"/> has made room.</summary>
    private Task StartPolygonEdit(NewRegion region) =>
        OpenPolygonEditAsync(new RegionEditSession(region.Id, region.Description), region.Name, region.IsHazard);

    /// <summary>Opens the first outline of a region for editing.</summary>
    private async Task EditRegion(SignalkRegion region)
    {
        // Now, not after the helm has given up another edit for it.
        if (!CanEditRegion(region) || !await EnterEditAsync()) return;
        // Another client may have changed it while the helm was asked.
        region = ResourceStore.GetRegion(region.Id) ?? region;
        if (!CanEditRegion(region)) return;
        if (region.OuterRings.Count > 1)
            Toasts.Warning("Editing the first ring only (multi-ring not yet supported)");
        await OpenPolygonEditAsync(new RegionEditSession(region), region.Name ?? "", region.IsHazard);
    }

    /// <summary>Whether a save of an edit of <paramref name="region"/> would be
    /// accepted. Tells the helm when not.</summary>
    private bool CanEditRegion(SignalkRegion region)
    {
        if (region.IsEditable) return true;
        Toasts.Error(region.OuterRings.Count == 0
            ? $"Region '{region.DisplayName}' has no outline that can be edited"
            : $"Region '{region.DisplayName}' cannot be edited here: part of it on the server could not be read");
        return false;
    }

    private async Task OpenPolygonEditAsync(RegionEditSession edit, string name, bool isHazard)
    {
        // Close the Layers panel so the chart is visible while editing.
        chartPanelOpen = false;
        _regionEdit = edit;
        polygonEditName = name;
        polygonEditIsHazard = isHazard;
        polygonEditCoords = edit.OpenedOutline;
        polygonEditStats = RegionStats(polygonEditCoords);
        if (!await OpenDrawingAsync("region", () => ReferenceEquals(_regionEdit, edit),
                () => edit.IsNew ? _editJs!.StartPolygonEditAsync() : _editJs!.LoadPolygonForEditAsync(edit.OpenedOutline),
                EndPolygonEditAsync)) return;
        polygonStatsTimer = new System.Threading.Timer(
            _ => _ = MirrorRegionAsync(), null,
            RouteStatsPollIntervalMs, RouteStatsPollIntervalMs);
        await MirrorRegionAsync();
    }

    /// <summary>Ends the open edit, which asks the helm when that loses
    /// something. False when it goes on.</summary>
    private async Task<bool> CancelPolygonEdit()
    {
        if (_regionEdit is not { } edit) return true;
        if (!await MayEndEditAsync("region", RegionSaves, () => _regionEdit, MirrorRegionAsync,
                () => _regionEdit!.IsUnsaved(polygonEditName, polygonEditIsHazard, polygonEditCoords),
                () => $"{polygonEditCoords.Length} vertices")) return false;
        if (ReferenceEquals(_regionEdit, edit)) await EndPolygonEditAsync();
        return true;
    }

    /// <summary>Ends the open region edit without a question.</summary>
    private async Task EndPolygonEditAsync()
    {
        _regionEdit = null;
        polygonEditCoords = [];
        polygonEditIsHazard = false;
        polygonStatsTimer?.Dispose();
        polygonStatsTimer = null;
        if (_editJs is null) return;
        try { await _editJs.StopPolygonEditAsync(); }
        catch (JSException ex) { Toasts.LogException(ex, "Close the region drawing"); }
    }

    private Task UndoLastPolygonVertex() =>
        ChangeDrawingAsync("region", static js => js.UndoLastPolygonVertexAsync(), MirrorRegionAsync);

    /// <summary>Reads the drawing into the panel. False when it cannot be
    /// read, or its edit has ended.</summary>
    private async Task<bool> MirrorRegionAsync()
    {
        if (_editJs is null || _regionEdit is not { } edit) return false;
        double[][]? coords;
        try { coords = await _editJs.GetPolygonEditCoordsAsync(); }
        catch (JSException) { return false; }   // the next poll reads it again
        if (coords is null || !ReferenceEquals(_regionEdit, edit)) return false;
        if (StoredPoints.Same(coords, polygonEditCoords)) return true;
        polygonEditCoords = coords;
        polygonEditStats = RegionStats(coords);
        await InvokeAsync(StateHasChanged);
        return true;
    }

    private static string RegionStats(double[][] coords) => coords.Length < 3
        ? $"{coords.Length} vertices"
        : $"{coords.Length} vertices / {FormatArea(PolygonGeometry.AreaSquareMeters(coords))}";

    // Metric area formatter. Under 1 ha show square metres; above,
    // switch to hectares or km^2 - matches what sailors expect for
    // anchorage / no-go zones.
    private static string FormatArea(double squareMeters)
    {
        if (squareMeters < 10_000) return $"{squareMeters:F0} m\u00B2";
        if (squareMeters < 1_000_000) return $"{squareMeters / 10_000:F2} ha";
        return $"{squareMeters / 1_000_000:F2} km\u00B2";
    }

    private Task RemovePolygonVertex(int index) =>
        ChangeDrawingAsync("region", js => js.RemovePolygonEditVertexAsync(index), MirrorRegionAsync);

    private Task SavePolygonRegion() => RegionSaves.RunAsync(SavePolygonRegionInner);

    // Only a save that succeeded ends the edit: after any other the drawing is
    // still there to correct or to save again, and Cancel is one tap away.
    private async Task SavePolygonRegionInner(CancellationToken ct)
    {
        if (_regionEdit is not { } edit) return;
        if (_editJs is null)
        {
            Toasts.Error(ChartNotReady);
            return;
        }
        string entered = polygonEditName;
        string name = edit.NameToSave(entered, $"Region {Time.GetLocalNow():yyyyMMdd-HHmm}");
        bool isHazard = polygonEditIsHazard;
        double[][] coords;
        ResourceWriteResult<SignalkRegion> r;
        try
        {
            var drawn = await _editJs.GetPolygonEditCoordsAsync();
            ct.ThrowIfCancellationRequested();
            // Cancelled meanwhile: there is nothing to save.
            if (!ReferenceEquals(_regionEdit, edit)) return;
            if (drawn is null)
            {
                Toasts.Error("The drawing could not be read, so nothing was saved");
                return;
            }
            coords = drawn;
            if (coords.Length < 3)
            {
                Toasts.Warning("Add at least 3 vertices before saving");
                return;
            }
            if (edit.IsNew)
            {
                r = await ResourceStore.CreatePolygonRegionAsync(
                    new NewRegion(edit.RegionId, name, edit.Description, isHazard), coords, ct);
            }
            else
            {
                var changes = edit.Changes(name, isHazard, coords);
                if (changes.IsEmpty)
                {
                    Toasts.Info("Nothing was changed on the region");
                    await EndPolygonEditAsync();
                    return;
                }
                edit.Sending(changes);
                r = await ResourceStore.UpdateRegionAsync(edit.RegionId, changes, ct);
                edit.Answered(changes, r.Outcome);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Toasts.LogException(ex, $"Save region '{name}'");
            return;
        }

        // The helm may have cancelled meanwhile, and started another edit.
        bool isOpen = ReferenceEquals(_regionEdit, edit);
        if (!r.Success)
        {
            string next = "";
            if (isOpen && r.Outcome == WriteOutcome.Gone && !ct.IsCancellationRequested)
            {
                _regionEdit = edit.AsNew();
                next = ". Save again to store this outline as a new region"
                    + (edit.IsPart ? ", without the other polygons and holes of the old one" : "");
            }
            Toasts.Error($"Save region '{name}' failed: {r.Error}{next}");
            return;
        }
        // The chart and the panel took changes while the save was under way.
        // Once it was given up the helm goes on with the edit, or has saved
        // it again; which outlines the server may have, it knows.
        double[][]? drawnNow = null;
        if (isOpen && !ct.IsCancellationRequested)
        {
            try { drawnNow = await _editJs.GetPolygonEditCoordsAsync(); }
            catch (JSException) { }
        }
        // Only now: until here the save can be given up, which says that it
        // may have been saved.
        Toasts.Success($"{(edit.IsNew ? "Saved" : "Updated")} region '{r.Value.DisplayName}' ({coords.Length} vertices){RegionsHiddenNote}");
        if (!ReferenceEquals(_regionEdit, edit) || ct.IsCancellationRequested) return;
        if (polygonEditName == entered) polygonEditName = name;
        var saved = edit.AfterSaving(name, isHazard, coords);
        if (drawnNow is not null && !saved.IsUnsaved(polygonEditName, polygonEditIsHazard, drawnNow))
        {
            await EndPolygonEditAsync();
            return;
        }
        _regionEdit = saved;
        Toasts.Warning(ChangedWhileSaving("region", isRead: drawnNow is not null));
    }
}
