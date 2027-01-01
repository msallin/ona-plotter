using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// The dialog that creates and edits the waypoints and the notes. What is
/// saved comes to the chart, the Layers panel and the place search through the
/// store, like any other change of them.
/// </summary>
public partial class Map
{
    // The open dialog; null when there is none. Where a new one goes is in it
    // from the start.
    private PinDraft? _pinDraft;
    private SaveGuard? _pinSaves;

    private SaveGuard PinSaves => _pinSaves ??= NewSaveGuard(() =>
        "No answer to the save. It may have been saved; saving again writes over it");

    private void CreateWaypoint(double lat, double lon) => OpenPinDialog(PinDraft.NewWaypoint(lat, lon, Settings.PositionFormat));

    private void CreateNote(double lat, double lon) => OpenPinDialog(PinDraft.NewNote(lat, lon));

    private void OpenPinDialog(PinDraft draft)
    {
        contextMenuVisible = false;
        _pinDraft = draft;
    }

    /// <summary>Opens the dialog for a waypoint, from its popup and from the
    /// Layers panel. Not for a MOB waypoint: it stays as raised, the record
    /// every plotter correlates with the MOB alarm. The copy at hand may be
    /// from before it became one, so the store's counts; the save looks once
    /// more at the server's.</summary>
    private void OpenWaypointEditDialog(SignalkWaypoint wp)
    {
        if ((ResourceStore.GetWaypoint(wp.Id) ?? wp).IsMob)
        {
            Toasts.Warning($"MOB waypoint '{wp.DisplayName}' cannot be edited (correlation preserved)");
            return;
        }
        OpenPinDialog(PinDraft.Of(wp, Settings.PositionFormat));
    }

    private void OpenNoteEditDialog(SignalkNote note) => OpenPinDialog(PinDraft.Of(note));

    private void CancelPinDialog() => _pinDraft = null;

    // The dialog offers it only for a draft that is complete.
    private Task SavePinAsync(PinDraft draft) =>
        PinSaves.RunAsync(ct => draft.IsWaypoint
            ? SavePinAsync(draft, entered => draft.IsEdit
                ? ResourceStore.UpdateWaypointAsync(draft.Id, entered.Name, entered.Description, draft.MoveTo(entered), ct)
                : ResourceStore.CreateWaypointAsync(
                    new(draft.Id, entered.Name!, entered.At!.Value.Lat, entered.At.Value.Lon, entered.Description), ct), ct)
            : SavePinAsync(draft, entered => draft.IsEdit
                ? ResourceStore.UpdateNoteAsync(draft.Id, entered.Name, entered.Description, ct)
                : ResourceStore.CreateNoteAsync(
                    new(draft.Id, entered.Name!, entered.Description!, entered.At!.Value.Lat, entered.At.Value.Lon), ct), ct));

    // Only a save that succeeded ends the dialog: after any other it is still
    // there with what the helm entered.
    private async Task SavePinAsync<T>(PinDraft draft,
        Func<PinChanges, Task<ResourceWriteResult<T>>> write, CancellationToken ct) where T : class
    {
        var shown = (draft.Name, draft.Description, draft.At);
        var entered = draft.Entered($"{(draft.IsWaypoint ? "WPT" : "Note")} {Time.GetLocalNow():HH:mm}");
        if (entered.IsNone)
        {
            Toasts.Info($"Nothing was changed on the {draft.What}");
            CancelPinDialog();
            return;
        }
        string label = ShortId.NameOr(entered.Name ?? draft.Name, draft.Id);
        ResourceWriteResult<T> r;
        try { r = await write(entered); }
        catch (Exception ex)
        {
            draft.MayBeStored(entered);
            if (ct.IsCancellationRequested) throw;
            Toasts.LogException(ex, $"Save {draft.What} '{label}'");
            return;
        }
        if (r.Success) draft.WasStored(entered);
        else if (r.Outcome is WriteOutcome.Unknown) draft.MayBeStored(entered);
        if (!r.Success)
        {
            // The helm may have closed the dialog meanwhile.
            string next = _pinDraft != draft ? "" : r.Outcome switch
            {
                WriteOutcome.Gone when draft.TryMakeNew() => $". Save again to store it as a new {draft.What}",
                WriteOutcome.Changed when r.Value is SignalkWaypoint now => WasMoved(draft, now),
                WriteOutcome.Stored or WriteOutcome.Refused or WriteOutcome.Unknown
                    or WriteOutcome.Gone or WriteOutcome.Changed => "",
            };
            Toasts.Error($"Save {draft.What} '{label}' failed: {r.Error}{next}");
            return;
        }
        Toasts.Success($"Saved {draft.What} '{label}'");
        // The helm may have closed the dialog meanwhile, and opened it anew.
        // Once the save was given up the dialog is the helm's again.
        if (ct.IsCancellationRequested || _pinDraft != draft) return;
        if ((draft.Name, draft.Description, draft.At) == shown) CancelPinDialog();
        else
        {
            // The next save writes it over this one, at the same id.
            if (entered.Name is { } sent && draft.Name == shown.Name) draft.Name = sent;
            Toasts.Warning(ChangedWhileSaving(draft.What));
        }
    }

    // Tells where another client put it and where the next save moves it, for
    // the dialog shows the place from before.
    private string WasMoved(PinDraft draft, SignalkWaypoint now)
    {
        draft.WasMoved(now.Latitude is { } lat && now.Longitude is { } lon ? (lat, lon) : null);
        string At(double? latitude, double? longitude) => CoordinateText.Position(latitude, longitude, Settings.PositionFormat);
        return $" to {At(now.Latitude, now.Longitude)}. Save again to move it to {At(draft.At?.Lat, draft.At?.Lon)}, or cancel";
    }
}
