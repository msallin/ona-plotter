using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Resources;

/// <summary>
/// One drawing of a region on the chart, from its start until it is saved or
/// cancelled: which region a save writes, whether that is a new one, and what
/// of it the helm changed. Every edit gets one of its own, so no save can
/// reach the region of an earlier edit.
/// </summary>
public sealed class RegionEditSession
{
    private readonly string? _openedName;
    private readonly bool _openedHazard;
    // The saves the server may have stored, as far as this app knows. A later
    // save writes again what one of them wrote, for going back to the opened
    // value is a change too then.
    private readonly List<RegionEdit> _sent = [];

    /// <summary>A new region, with the id it gets and the description entered
    /// for it.</summary>
    public RegionEditSession(string newId, string description)
    {
        RegionId = newId;
        Description = description;
        IsNew = true;
    }

    /// <summary>An edit of <paramref name="region"/>, which has to be
    /// <see cref="SignalkRegion.IsEditable"/>: of its first outline.</summary>
    public RegionEditSession(SignalkRegion region)
        : this(region.Id, region.Description ?? "", region.Name ?? "", region.IsHazard,
            region.OuterRings[0][..PolygonGeometry.OpenLength(region.OuterRings[0])], region.HasMoreThanOneRing)
    {
    }

    private RegionEditSession(
        string id, string description, string name, bool isHazard, double[][] outline, bool isPart)
    {
        RegionId = id;
        Description = description;
        _openedName = name;
        _openedHazard = isHazard;
        OpenedOutline = outline;
        IsPart = isPart;
    }

    /// <summary>The region a save writes.</summary>
    public string RegionId { get; }

    /// <summary>Whether a save creates the region.</summary>
    public bool IsNew { get; }

    /// <summary>The description of a new region. An edit does not offer
    /// it, so it does not write it either.</summary>
    public string Description { get; }

    /// <summary>The outline to edit, without the vertex that closes
    /// it.</summary>
    public double[][] OpenedOutline { get; } = [];

    /// <summary>Whether the region has more than the outline to edit: holes
    /// or other polygons.</summary>
    public bool IsPart { get; }

    /// <summary>The edit that goes on from a save of these values that was
    /// stored.</summary>
    public RegionEditSession AfterSaving(string name, bool isHazard, double[][] vertices) =>
        new(RegionId, Description, name, isHazard, vertices, IsPart);

    /// <summary>The same drawing as a new region, for when the one it edits
    /// is not on the server any more.</summary>
    public RegionEditSession AsNew() => new(ResourceId.New(), Description);

    /// <summary>The name to save for what the helm entered:
    /// <paramref name="fallback"/> for none, unless the region had none
    /// before.</summary>
    public string NameToSave(string entered, string fallback) =>
        string.IsNullOrWhiteSpace(entered) && entered != _openedName ? fallback : entered;

    /// <summary>What to write over the stored region for the values the helm
    /// has now. A value the helm did not change is left out, so that another
    /// client's change to it stands.</summary>
    public RegionEdit Changes(string name, bool isHazard, double[][] vertices)
    {
        List<double[][]> known = [OpenedOutline];
        bool nameSent = false, hazardSent = false;
        foreach (var sent in _sent)
        {
            if (sent.Vertices is { } outline) known.Add(outline);
            nameSent |= sent.Name is not null;
            hazardSent |= sent.IsHazard is not null;
        }
        return new RegionEdit(
            known.Count > 1 || !PolygonGeometry.SameRing(vertices, OpenedOutline) ? vertices : null, known,
            nameSent || name != _openedName ? name : null,
            hazardSent || isHazard != _openedHazard ? isHazard : null);
    }

    /// <summary>Whether ending the edit loses something: a vertex of a new
    /// region, or a change of the helm's to an old one.</summary>
    public bool IsUnsaved(string name, bool isHazard, double[][] vertices) =>
        IsNew
            ? vertices.Length > 0
            : _sent.Count > 0 || name != _openedName || isHazard != _openedHazard
                || !PolygonGeometry.SameRing(vertices, OpenedOutline);

    /// <summary>Call before <paramref name="edit"/> is sent: from then on the
    /// server may have it. Nothing is sent of an empty one.</summary>
    public void Sending(RegionEdit edit)
    {
        if (!edit.IsEmpty) _sent.Add(edit);
    }

    /// <summary>Call with what became of <paramref name="edit"/>.</summary>
    public void Answered(RegionEdit edit, WriteOutcome outcome)
    {
        if (outcome is not (WriteOutcome.Stored or WriteOutcome.Unknown)) _sent.Remove(edit);
    }
}
