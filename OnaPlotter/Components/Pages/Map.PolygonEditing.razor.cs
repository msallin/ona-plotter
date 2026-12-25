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
    // The drawing as the panel shows it.
    private double[][] polygonEditCoords = [];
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
    private void StartPolygonEdit(NewRegion region) =>
        OpenPolygonEdit(new RegionEditSession(region.Id, region.Description), region.Name, region.IsHazard);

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
        OpenPolygonEdit(new RegionEditSession(region), region.Name ?? "", region.IsHazard);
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

    private void OpenPolygonEdit(RegionEditSession edit, string name, bool isHazard)
    {
        // Close the Layers panel so the chart is visible while editing.
        chartPanelOpen = false;
        _regionEdit = edit;
        polygonEditName = name;
        polygonEditIsHazard = isHazard;
        polygonEditCoords = edit.OpenedOutline;
        polygonEditStats = RegionStats(polygonEditCoords);
        OpenDrawing("region", () =>
        {
            if (edit.IsNew) _map!.Layers.Edit.StartPolygonEdit();
            else _map!.Layers.Edit.LoadPolygonForEdit(edit.OpenedOutline);
        }, EndPolygonEdit);
    }

    /// <summary>Ends the open edit, which asks the helm when that loses
    /// something. False when it goes on.</summary>
    private async Task<bool> CancelPolygonEdit()
    {
        if (_regionEdit is not { } edit) return true;
        if (!await MayEndEditAsync("region", RegionSaves, () => _regionEdit,
                () => _regionEdit!.IsUnsaved(polygonEditName, polygonEditIsHazard, polygonEditCoords),
                () => $"{polygonEditCoords.Length} vertices")) return false;
        if (ReferenceEquals(_regionEdit, edit)) EndPolygonEdit();
        return true;
    }

    /// <summary>Ends the open region edit without a question.</summary>
    private void EndPolygonEdit()
    {
        _regionEdit = null;
        polygonEditCoords = [];
        polygonEditIsHazard = false;
        Attempt("Close the region drawing", () =>
        {
            StopFollowingDrawing();
            _map?.Layers.Edit.StopPolygonEdit();
        });
    }

    private void UndoLastPolygonVertex() => ChangeDrawing(static edit => edit.UndoLastPolygonVertex());

    /// <summary>Reads the drawing into the panel.</summary>
    private void MirrorRegion()
    {
        if (!polygonEditMode || _map?.Layers.Edit.GetPolygonEditCoords() is not { } coords) return;
        if (StoredPoints.Same(coords, polygonEditCoords)) return;
        polygonEditCoords = coords;
        polygonEditStats = RegionStats(coords);
        StateHasChanged();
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

    private void RemovePolygonVertex(int index) => ChangeDrawing(edit => edit.RemovePolygonEditVertex(index));

    private Task SavePolygonRegion() => RegionSaves.RunAsync(SavePolygonRegionInner);

    // Only a save that succeeded ends the edit: after any other the drawing is
    // still there to correct or to save again, and Cancel is one tap away.
    private async Task SavePolygonRegionInner(CancellationToken ct)
    {
        if (_regionEdit is not { } edit) return;
        if (_map is null)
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
            if (_map.Layers.Edit.GetPolygonEditCoords() is not { } drawn)
            {
                Toasts.Error(DrawingUnread);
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
                    EndPolygonEdit();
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
        if (isOpen && !ct.IsCancellationRequested) MirrorRegion();
        // Only now: until here the save can be given up, which says that it
        // may have been saved.
        Toasts.Success($"{(edit.IsNew ? "Saved" : "Updated")} region '{r.Value.DisplayName}' ({coords.Length} vertices){RegionsHiddenNote}");
        if (!ReferenceEquals(_regionEdit, edit) || ct.IsCancellationRequested) return;
        if (polygonEditName == entered) polygonEditName = name;
        var saved = edit.AfterSaving(name, isHazard, coords);
        if (!saved.IsUnsaved(polygonEditName, polygonEditIsHazard, polygonEditCoords))
        {
            EndPolygonEdit();
            return;
        }
        _regionEdit = saved;
        Toasts.Warning(ChangedWhileSaving("region"));
    }
}
