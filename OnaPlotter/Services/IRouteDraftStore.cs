using OnaPlotter.Models;

namespace OnaPlotter.Services;

/// <summary>
/// LocalStorage-backed snapshots of route edits whose save is not known to
/// have reached the server, one per edit (<see cref="RouteDraft.Id"/>), so
/// that no edit can overwrite or drop the draft of another.
///
/// <para>Lifecycle: a save calls <see cref="SaveAsync"/> before it writes to
/// the server and <see cref="ClearAsync"/> once the server has it; so does
/// the helm discarding the edit. The start of the chart page offers what
/// <see cref="LoadAsync"/> still finds (network drop, accidental tab close,
/// "logged out" save failure).</para>
/// </summary>
public interface IRouteDraftStore
{
    /// <summary>The kept drafts, oldest first, without those under a
    /// <see cref="Hold"/> in this tab or another. One that cannot be drawn as
    /// a route is dropped. Takes half a second when there are any: the other
    /// tabs are asked.</summary>
    Task<IReadOnlyList<RouteDraft>> LoadAsync(CancellationToken ct = default);

    /// <summary>Keeps <paramref name="draft"/>, in the place of an earlier one
    /// of the same edit.</summary>
    Task SaveAsync(RouteDraft draft, CancellationToken ct = default);

    /// <summary>Has <see cref="LoadAsync"/> leave the draft with
    /// <paramref name="id"/> out, in every tab, until the hold is disposed:
    /// its edit is open, or a save of it is under way and what becomes of it
    /// is not known yet.</summary>
    IDisposable Hold(string? id);

    /// <summary>Takes a draft that was offered, to restore or discard it: it
    /// is under a <see cref="Hold"/> until the result is disposed. Null when
    /// it was taken, saved again or cleared since <see cref="LoadAsync"/> gave
    /// it: of the tabs that offer the same draft one gets it.</summary>
    Task<IDisposable?> TakeAsync(RouteDraft offered);

    /// <summary>Drops the draft with <paramref name="id"/>; nothing happens
    /// when there is none.</summary>
    Task ClearAsync(string? id, CancellationToken ct = default);
}
