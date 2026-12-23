using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Components.Map;

/// <summary>What the helm enters in the dialog for a new waypoint or note, or
/// for an edit of one. One object for each time the dialog is opened.</summary>
public sealed class PinDraft
{
    // What an edit showed at first; null for one that a save has to write
    // whether the helm changed it or not.
    private string? _shownName, _shownDescription;

    private PinDraft() { }

    /// <summary>A waypoint, or else a note.</summary>
    public bool IsWaypoint { get; private init; }

    /// <summary>"waypoint" or "note".</summary>
    public string What => IsWaypoint ? "waypoint" : "note";

    /// <summary>The id on the server, the same however often the save is
    /// tried.</summary>
    public string Id { get; private set; } = "";

    /// <summary>It is an edit of one that is on the server.</summary>
    public bool IsEdit { get; private set; }

    /// <summary>Where it is; null for an edited one without a readable
    /// position.</summary>
    public (double Lat, double Lon)? At { get; private init; }

    /// <summary>The name of the waypoint, the title of the note.</summary>
    public string Name { get; set; } = "";

    public string Description { get; set; } = "";

    /// <summary>A new one at a place on the chart.</summary>
    public static PinDraft New(bool isWaypoint, double lat, double lon) =>
        new() { IsWaypoint = isWaypoint, Id = ResourceId.New(), At = (lat, lon) };

    public static PinDraft Of(SignalkWaypoint wp) => Edit(true, wp.Id,
        wp.Latitude is { } lat && wp.Longitude is { } lon ? (lat, lon) : null, wp.Name, wp.Description);

    public static PinDraft Of(SignalkNote note) => Edit(false, note.Id,
        note.Position is { } at ? (at.Latitude, at.Longitude) : null, note.Title, note.Description);

    private static PinDraft Edit(bool isWaypoint, string id, (double, double)? at, string? name, string? description) => new()
    {
        IsWaypoint = isWaypoint,
        Id = id,
        IsEdit = true,
        At = at,
        Name = name ?? "",
        Description = description ?? "",
        _shownName = name ?? "",
        _shownDescription = description ?? "",
    };

    /// <summary>What a save writes: the name and the description, null for one
    /// that an edit left as it was, so that it does not undo what another
    /// client made of that one meanwhile.</summary>
    /// <param name="defaultName">For a name left blank.</param>
    public (string? Name, string? Description) Entered(string defaultName) => (
        Name == _shownName ? null : string.IsNullOrWhiteSpace(Name) ? defaultName : Name,
        Description == _shownDescription ? null : Description.Trim());

    /// <summary>The server may have the text that a save sent, so the next save
    /// writes that one again, also when the helm put it back to what the dialog
    /// showed at first.</summary>
    /// <param name="name">The name sent, null for none.</param>
    /// <param name="description">The description sent, null for none.</param>
    public void MayBeStored(string? name, string? description)
    {
        if (name is not null) _shownName = null;
        if (description is not null) _shownDescription = null;
    }

    /// <summary>Makes the edit of one that is gone from the server a new one.
    /// False when there is no place for it.</summary>
    public bool TryMakeNew()
    {
        if (At is null) return false;
        Id = ResourceId.New();
        IsEdit = false;
        _shownName = _shownDescription = null;
        return true;
    }
}
