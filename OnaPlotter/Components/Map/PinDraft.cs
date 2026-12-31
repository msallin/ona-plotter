using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Map;

/// <summary>What the helm enters in the dialog for a new waypoint or note, or
/// for an edit of one. One object for each time the dialog is opened.</summary>
public sealed class PinDraft
{
    // What an edit showed at first; null for one that a save has to write
    // whether the helm changed it or not.
    private string? _shownName, _shownDescription;
    private (double Lat, double Lon)? _shownAt;

    // Where the helm last knew an edited one to be on the server: where it was
    // when the dialog opened, where a save put it, or where another client did.
    private (double Lat, double Lon)? _toldAt;

    // Where saves without an answer may have put it since.
    private readonly List<(double Lat, double Lon)?> _maybeAt = [];

    // Where a note is, which the dialog does not change. Not read for a
    // waypoint, whose place is the one entered.
    private (double Lat, double Lon)? _noteAt;

    private PinDraft(string id) => Id = id;

    /// <summary>A waypoint, or else a note.</summary>
    public bool IsWaypoint { get; private init; }

    /// <summary>"waypoint" or "note".</summary>
    public string What => IsWaypoint ? "waypoint" : "note";

    /// <summary>The id on the server, the same however often the save is
    /// tried.</summary>
    public string Id { get; private set; }

    /// <summary>It is an edit of one that is on the server.</summary>
    public bool IsEdit { get; private set; }

    /// <summary>The position of a waypoint as it is entered; null for a
    /// note.</summary>
    public PositionEntry? Position { get; private init; }

    /// <summary>Where it is; null for an edited one without a readable
    /// position, and while the one entered cannot be read.</summary>
    public (double Lat, double Lon)? At => Position is { } entry ? entry.Value : _noteAt;

    /// <summary>It can be saved: there is no position entered that cannot be
    /// read.</summary>
    public bool IsComplete => Position is null || Position.Value is not null;

    /// <summary>The name of the waypoint, the title of the note.</summary>
    public string Name { get; set; } = "";

    public string Description { get; set; } = "";

    /// <summary>A new waypoint, at a place on the chart to begin with.</summary>
    public static PinDraft NewWaypoint(double lat, double lon, CoordinateFormat format) =>
        new(ResourceId.New()) { IsWaypoint = true, Position = new PositionEntry((lat, lon), format) };

    /// <summary>A new note at a place on the chart.</summary>
    public static PinDraft NewNote(double lat, double lon) => new(ResourceId.New()) { _noteAt = (lat, lon) };

    public static PinDraft Of(SignalkWaypoint wp, CoordinateFormat format)
    {
        (double, double)? at = wp.Latitude is { } lat && wp.Longitude is { } lon ? (lat, lon) : null;
        return Edit(true, wp.Id, at, new PositionEntry(at, format), wp.Name, wp.Description);
    }

    /// <summary>Of a note of the store, which keeps only those with a
    /// position.</summary>
    public static PinDraft Of(SignalkNote note) => Edit(false, note.Id,
        (note.Position!.Latitude, note.Position.Longitude), null, note.Title, note.Description);

    private static PinDraft Edit(bool isWaypoint, string id, (double, double)? at, PositionEntry? position,
        string? name, string? description) => new(id)
    {
        IsWaypoint = isWaypoint,
        IsEdit = true,
        Position = position,
        Name = name ?? "",
        Description = description ?? "",
        _noteAt = at,
        _shownAt = at,
        _toldAt = at,
        _shownName = name ?? "",
        _shownDescription = description ?? "",
    };

    // What the last Take put into a field, and what the helm had entered there
    // before it.
    private (string Filled, string Own)? _takenName, _takenDescription;

    // The sender's line added by the last Take.
    private string? _from;

    /// <summary>Takes what another plotter shared. What that leaves out is what
    /// the helm entered, not what a share taken before filled in. Who shared it
    /// goes under the description, to be saved or edited with it.</summary>
    public void Take(SharedPin shared)
    {
        string name = _takenName is { } filled && Name == filled.Filled ? filled.Own : Name;
        Name = shared.Name ?? name;
        _takenName = (Name, name);

        string description = _takenDescription is { } taken && Description == taken.Filled ? taken.Own
            : _from is null ? Description : WithoutLine(Description, _from);
        string text = shared.Description ?? description;
        _from = shared.From;
        Description = _from is null || Lines(text).Contains(_from) ? text
            : text.Length == 0 ? _from : $"{text.TrimEnd()}\n{_from}";
        _takenDescription = (Description, description);

        // Only the dialog of a waypoint takes a share.
        Position!.Take(shared.Lat, shared.Lon);
    }

    private static IEnumerable<string> Lines(string text) => text.Split('\n').Select(line => line.TrimEnd('\r'));

    // Example: ("Sand\nFrom A", "From A") -> "Sand", while "From Anna's list" stays.
    private static string WithoutLine(string text, string line) =>
        string.Join('\n', Lines(text).Where(other => other != line)).TrimEnd();

    /// <summary>What a save writes.</summary>
    /// <param name="defaultName">For a name left blank.</param>
    public PinChanges Entered(string defaultName) => new(
        Name == _shownName ? null : string.IsNullOrWhiteSpace(Name) ? defaultName : Name,
        Description == _shownDescription ? null : Description.Trim(),
        At == _shownAt ? null : At);

    /// <summary>The server may have what a save sent, so the next save writes
    /// that again, also when the helm put it back to what the dialog showed at
    /// first.</summary>
    public void MayBeStored(PinChanges sent)
    {
        if (sent.Name is not null) _shownName = null;
        if (sent.Description is not null) _shownDescription = null;
        if (sent.At is null) return;
        _shownAt = null;
        _maybeAt.Add(sent.At);
    }

    /// <summary>The server has what a save sent. The dialog may still be open,
    /// for more was entered meanwhile.</summary>
    public void WasStored(PinChanges sent)
    {
        MayBeStored(sent);
        if (sent.At is { } at) WasTold(at);
    }

    /// <summary>The move of an edit to where the helm entered; null when it was
    /// not moved.</summary>
    public WaypointMove? MoveTo(PinChanges entered) =>
        entered.At is { } to ? new WaypointMove(to.Lat, to.Lon, [_toldAt, .. _maybeAt]) : null;

    /// <summary>The helm was told that another client moved it. The next save
    /// moves it from there, and from nowhere it was before.</summary>
    /// <param name="at">Where it is now; null without a readable
    /// position.</param>
    public void WasMoved((double Lat, double Lon)? at)
    {
        _shownAt = null;
        WasTold(at);
    }

    // A save from before this that reaches the server only now is told as any
    // other move.
    private void WasTold((double Lat, double Lon)? at)
    {
        _toldAt = at;
        _maybeAt.Clear();
    }

    /// <summary>Makes the edit of one that is gone from the server a new one.
    /// False when there is no place for it.</summary>
    public bool TryMakeNew()
    {
        if (At is null) return false;
        Id = ResourceId.New();
        IsEdit = false;
        _shownName = _shownDescription = null;
        _shownAt = null;
        return true;
    }
}

/// <summary>What a save of a waypoint or a note writes; null for what an edit
/// left as it was, so that it does not undo what another client made of it
/// meanwhile.</summary>
/// <param name="Name">The name of the waypoint, the title of the note.</param>
/// <param name="Description">The description.</param>
/// <param name="At">The position. An edited note has none to write: it does
/// not move.</param>
public readonly record struct PinChanges(string? Name, string? Description, (double Lat, double Lon)? At)
{
    /// <summary>Nothing was changed.</summary>
    public bool IsNone => this == default;
}
