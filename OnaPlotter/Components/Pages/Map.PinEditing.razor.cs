using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// The dialog that creates and edits the waypoints and the notes. What is
/// saved comes to the chart, the Layers panel and the place search through the
/// store, like any other change of them.
/// </summary>
public partial class Map
{
    // The open dialog; null when there is none. Where a new one goes is in it
    // from the start: the context menu's position moves on with its next
    // opening, which the dialog does not block.
    private PinDraft? _pinDraft;
    private SaveGuard? _pinSaves;

    private SaveGuard PinSaves => _pinSaves ??= NewSaveGuard(() =>
        "No answer to the save. It may have been saved; saving again writes over it");

    private void CreateWaypointHere() => OpenPinDialog(PinDraft.New(isWaypoint: true, contextMenuLat, contextMenuLon));

    private void CreateNoteHere() => OpenPinDialog(PinDraft.New(isWaypoint: false, contextMenuLat, contextMenuLon));

    private void OpenPinDialog(PinDraft draft)
    {
        contextMenuVisible = false;
        _pinDraft = draft;
    }

    /// <summary>Opens the dialog for a waypoint, from its popup and from the
    /// Layers panel. Not for a MOB waypoint: it stays as raised, the record
    /// every plotter correlates with the MOB alarm. The copy at hand may be
    /// from before it became one, so the store's is looked at too; the save
    /// looks once more at the server's.</summary>
    private void OpenWaypointEditDialog(SignalkWaypoint wp)
    {
        if (wp.IsMob || ResourceStore.GetWaypoint(wp.Id)?.IsMob == true)
        {
            Toasts.Warning($"MOB waypoint '{wp.Name ?? wp.Id}' cannot be edited (correlation preserved)");
            return;
        }
        OpenPinDialog(PinDraft.Of(wp));
    }

    private void OpenNoteEditDialog(SignalkNote note) => OpenPinDialog(PinDraft.Of(note));

    private void CancelPinDialog() => _pinDraft = null;

    private Task SavePinAsync()
    {
        if (_pinDraft is not { } draft) return Task.CompletedTask;
        return PinSaves.RunAsync(ct => draft.IsWaypoint
            ? SavePinAsync(draft, (name, description) => draft.IsEdit
                ? ResourceStore.UpdateWaypointAsync(draft.Id, name, description, ct)
                : ResourceStore.CreateWaypointAsync(
                    new(draft.Id, name!, draft.At!.Value.Lat, draft.At.Value.Lon, description), ct), ct)
            : SavePinAsync(draft, (name, description) => draft.IsEdit
                ? ResourceStore.UpdateNoteAsync(draft.Id, name, description, ct)
                : ResourceStore.CreateNoteAsync(
                    new(draft.Id, name!, description!, draft.At!.Value.Lat, draft.At.Value.Lon), ct), ct));
    }

    // Only a save that succeeded ends the dialog: after any other it is still
    // there with what the helm entered.
    private async Task SavePinAsync<T>(PinDraft draft,
        Func<string?, string?, Task<ResourceWriteResult<T>>> write, CancellationToken ct) where T : class
    {
        var shown = (draft.Name, draft.Description);
        var (name, description) = draft.Entered($"{(draft.IsWaypoint ? "WPT" : "Note")} {Time.GetLocalNow():HH:mm}");
        if (name is null && description is null)
        {
            Toasts.Info($"Nothing was changed on the {draft.What}");
            CancelPinDialog();
            return;
        }
        string label = name ?? draft.Name;
        ResourceWriteResult<T> r;
        try { r = await write(name, description); }
        catch (Exception ex)
        {
            draft.MayBeStored(name, description);
            if (ct.IsCancellationRequested) throw;
            Toasts.LogException(ex, $"Save {draft.What} '{label}'");
            return;
        }
        if (r.Outcome is WriteOutcome.Stored or WriteOutcome.Unknown) draft.MayBeStored(name, description);
        if (!r.Success)
        {
            // The helm may have closed the dialog meanwhile.
            string next = r.Outcome == WriteOutcome.Gone && _pinDraft == draft && draft.TryMakeNew()
                ? $". Save again to store it as a new {draft.What}"
                : "";
            Toasts.Error($"Save {draft.What} '{label}' failed: {r.Error}{next}");
            return;
        }
        string hidden = draft.IsWaypoint || notesVisible ? "" : "; notes are hidden on the chart";
        Toasts.Success($"Saved {draft.What} '{label}'{hidden}");
        // The helm may have closed the dialog meanwhile, and opened it anew.
        // Once the save was given up the dialog is the helm's again.
        if (ct.IsCancellationRequested || _pinDraft != draft) return;
        if ((draft.Name, draft.Description) == shown) CancelPinDialog();
        else
        {
            // The next save writes it over this one, at the same id.
            if (draft.Name == shown.Name) draft.Name = label;
            Toasts.Warning(ChangedWhileSaving(draft.What));
        }
    }
}
