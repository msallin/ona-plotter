namespace OnaPlotter.Models;

/// <summary>
/// The type of a point of interest of the Crow's Nest plugin, in the order of
/// the Layers panel and of its symbols. Buoys, beacons and lights
/// (<c>Navigational</c>) have none: they are not read.
/// <para>When adding one: its name in <c>CrowsNestNotesApi</c>, its
/// <c>SpriteShape</c> and glyph in <c>wwwroot/js/gl/glCrowsNestSprites.js</c>,
/// its row in <c>CrowsNestSection.razor</c>, its key in <c>SettingKeys</c> and
/// <c>AppSettingsService</c>.</para>
/// </summary>
public enum CrowsNestType
{
    Marina,
    BoatRamp,
    Anchorage,
    Hazard,
    Business,
    Bridge,
    Lock,
    Dam,
    Ferry,
    Inlet,
    LocalKnowledge,
    Airport,
    /// <summary>A type this version does not know.</summary>
    Other,
}

/// <summary>
/// One point of interest of the plugin. It is advisory: it raises no alarm and
/// is not part of the chart. All text is third-party.
/// </summary>
/// <param name="Name">Null where the source gives none.</param>
/// <param name="Sources">The ids of all its sources, joined by ','. One string,
/// so that an unchanged point of a repeat is an equal record.</param>
/// <param name="Url">The point at its source, an http(s) address.</param>
public sealed record CrowsNestPoint(string Id, CrowsNestType Type, double Lat, double Lon,
    string? Name, string Sources, string? Attribution, string? Url);

/// <summary>The points of one list answer.</summary>
/// <param name="Answered">Every source an entry names. One that is missing may
/// only have been too slow.</param>
/// <param name="IsCut">There were more points than are kept.</param>
public sealed record CrowsNestAnswer(IReadOnlyList<CrowsNestPoint> Points, IReadOnlySet<string> Answered, bool IsCut);

/// <summary>The details of one point.</summary>
/// <param name="IsNewer">Of a schema this version does not know, so no
/// section is read.</param>
public sealed record CrowsNestDetail(IReadOnlyList<CrowsNestDetailSection> Sections, bool IsNewer);

public sealed record CrowsNestDetailSection(string Id, string Title, IReadOnlyList<CrowsNestItem> Items);

/// <summary>One labelled value: exactly one of <paramref name="Text"/>,
/// <paramref name="Number"/> and <paramref name="Flag"/> is set.</summary>
public sealed record CrowsNestItem(string Label, CrowsNestItemKind Kind, string? Text, double? Number, bool? Flag,
    string? Unit);

/// <summary>How the plugin means a value; an unknown kind is text.</summary>
public enum CrowsNestItemKind
{
    Text,
    Measure,
    Count,
    Availability,
    Flag,
    Rating,
    Link,
    Note,
}
