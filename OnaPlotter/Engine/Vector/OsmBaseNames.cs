using OnaPlotter.Engine.Map.Labels;

namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Which names of the reference map (<see cref="OsmBaseStyle"/>) are shown, from
/// which zoom and in which look, from the name layers of the OpenMapTiles
/// schema.
/// </summary>
public static class OsmBaseNames
{
    /// <summary>How the names of a class are shown.</summary>
    /// <param name="MinZoom">The first camera zoom, rounded as the tiles' is,
    /// that has them.</param>
    /// <param name="Most">So many of them at most.</param>
    public readonly record struct Appearance(int MinZoom, LabelPriority Priority, LabelLook Look, int Most = 100);

    // Of the cities, those a chart of a whole coast has: the large ports.
    private const ushort MajorCityRank = 12;

    // The rules of a layer follow each other.
    private static readonly NameRule[] AllRules =
    [
        new("place", "class", "city", NameClass.MajorCity, MajorCityRank),
        new("place", "class", "city", NameClass.City),
        new("place", "class", "town", NameClass.Town),
        new("place", "class", "village", NameClass.Village),
        new("place", "class", "island", NameClass.Island),
        new("place", "class", "suburb", NameClass.Suburb),
        new("place", "class", "quarter", NameClass.Suburb),
        new("place", "class", "neighbourhood", NameClass.Hamlet),
        new("place", "class", "hamlet", NameClass.Hamlet),
        new("place", "class", "isolated_dwelling", NameClass.Hamlet),
        new("water_name", "class", "ocean", NameClass.Sea),
        new("water_name", "class", "sea", NameClass.Sea),
        new("water_name", "class", "bay", NameClass.Bay),
        new("water_name", "class", "strait", NameClass.Strait),
        new("water_name", "class", "lake", NameClass.Lake),
        new("waterway", "class", "river", NameClass.River),
        new("waterway", "class", "canal", NameClass.Canal),
        new("poi", "subclass", "marina", NameClass.Marina),
        new("poi", "subclass", "harbour", NameClass.Marina),
        new("poi", "subclass", "dock", NameClass.Dock),
        new("poi", "subclass", "ferry_terminal", NameClass.FerryTerminal),
    ];

    public static ReadOnlySpan<NameRule> Rules => AllRules;

    /// <summary>Whether the names of a class are ever shown from tiles of this
    /// zoom: the camera is one zoom further in, or at the last zoom of the tiles
    /// any.</summary>
    public static bool IsShownAt(NameClass name, int tileZoom) =>
        tileZoom >= OsmBaseStyle.MaxZoom || Of(name).MinZoom <= tileZoom + 1;

    /// <summary>Whether the lines of a layer come whole into every tile they
    /// touch, so that one tile alone can tell their middle; those of the others
    /// end a little past the tile's edge.</summary>
    public static bool HasWholeLines(ReadOnlySpan<char> layer) => layer is "water_name";

    /// <summary>Whether the name comes from the points of interest, which the
    /// app can draw itself with their names.</summary>
    public static bool IsHarbour(NameClass name) => name is NameClass.Marina or NameClass.Dock;

    public static Appearance Of(NameClass name) => name switch
    {
        NameClass.Marina => new(15, LabelPriority.PlaceMajor, LabelLook.MapName),
        NameClass.MajorCity => new(0, LabelPriority.PlaceMajor, LabelLook.MapCity),
        NameClass.City => new(8, LabelPriority.PlaceMajor, LabelLook.MapCity),
        NameClass.Island => new(8, LabelPriority.PlaceMajor, LabelLook.MapName),
        NameClass.Town => new(9, LabelPriority.PlaceMajor, LabelLook.MapName),
        // Tiles of small scale have only the large bays, the Bay of Biscay
        // among them.
        NameClass.Sea or NameClass.Bay => new(0, LabelPriority.Place, LabelLook.WaterName),
        // An archipelago has a hundred to a tile.
        NameClass.Strait => new(10, LabelPriority.Place, LabelLook.WaterName),
        NameClass.Dock => new(15, LabelPriority.Place, LabelLook.MapName),
        // The tiles have every brook, and few that a boat goes up.
        NameClass.River => new(9, LabelPriority.Place, LabelLook.WaterName, Most: 8),
        NameClass.Village => new(11, LabelPriority.Place, LabelLook.MapName),
        // Few of the quarters of a city: they say little to a boat.
        NameClass.Suburb => new(13, LabelPriority.Place, LabelLook.MapName, Most: 20),
        NameClass.Canal => new(13, LabelPriority.Place, LabelLook.WaterName),
        NameClass.Hamlet => new(14, LabelPriority.Place, LabelLook.MapName, Most: 20),
        NameClass.FerryTerminal => new(16, LabelPriority.Place, LabelLook.MapName),
        NameClass.Lake => new(14, LabelPriority.Place, LabelLook.WaterName),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "no name class"),
    };
}
