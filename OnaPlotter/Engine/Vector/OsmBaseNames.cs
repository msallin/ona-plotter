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

    // A rule for the first ranks of a value is followed by one for the others.
    private static readonly NameLayer[] AllLayers =
    [
        new("place", "class",
        [
            new("city", NameClass.MajorCity, MajorCityRank),
            new("city", NameClass.City),
            new("town", NameClass.Town),
            new("village", NameClass.Village),
            new("island", NameClass.Island),
            new("suburb", NameClass.Suburb),
            new("quarter", NameClass.Suburb),
            new("neighbourhood", NameClass.Hamlet),
            new("hamlet", NameClass.Hamlet),
            new("isolated_dwelling", NameClass.Hamlet),
        ]),
        new("water_name", "class",
        [
            new("ocean", NameClass.Sea),
            new("sea", NameClass.Sea),
            new("bay", NameClass.Bay),
            new("strait", NameClass.Strait),
            new("lake", NameClass.Lake),
        ])
        { HasWholeLines = true },
        new("waterway", "class",
        [
            new("river", NameClass.River),
            new("canal", NameClass.Canal),
        ]),
        new("poi", "subclass",
        [
            new("marina", NameClass.Marina),
            new("harbour", NameClass.Harbour),
            new("dock", NameClass.Dock),
            // The tiles do not tell a sailing club from a school or a
            // federation: all of them get the plain look, without the anchor.
            new("sailing", NameClass.Dock),
            new("harbour_master", NameClass.Dock),
            new("ferry_terminal", NameClass.FerryTerminal),
        ]),
        new("park", "class",
        [
            new(NameRule.AnyValue, NameClass.Park) { Except = OsmBaseStyle.NotReserveClasses },
        ]),
        new("aerodrome_label", "class",
        [
            new("international", NameClass.Airport),
            new("public", NameClass.Airport),
            new("regional", NameClass.Airport),
            new("military", NameClass.Airport),
            new("private", NameClass.Airport),
            new("other", NameClass.Airport),
        ]),
    ];

    public static ReadOnlySpan<NameLayer> Layers => AllLayers;

    /// <summary>Whether the names of a class are ever shown from tiles of this
    /// zoom: the camera is one zoom further in, or at the last zoom of the tiles
    /// any.</summary>
    public static bool IsShownAt(NameClass name, int tileZoom) =>
        tileZoom >= OsmBaseStyle.MaxZoom || Of(name).MinZoom <= tileZoom + 1;

    /// <summary>What stands before a name of a class to say what it is. In
    /// text presentation (U+FE0E), or some browsers draw a coloured emoji.</summary>
    public static string SymbolOf(NameClass name) => name switch
    {
        NameClass.Marina or NameClass.Harbour => "\u2693\uFE0E ",
        NameClass.Airport => "\u2708\uFE0E ",
        _ => "",
    };

    public static Appearance Of(NameClass name) => name switch
    {
        NameClass.Marina or NameClass.Harbour => new(15, LabelPriority.PlaceMajor, LabelLook.MapName),
        NameClass.MajorCity => new(0, LabelPriority.PlaceMajor, LabelLook.MapCity),
        NameClass.City => new(8, LabelPriority.PlaceMajor, LabelLook.MapCity),
        NameClass.Island => new(8, LabelPriority.PlaceMajor, LabelLook.MapName),
        NameClass.Town => new(9, LabelPriority.PlaceMajor, LabelLook.MapName),
        // Tiles of small scale have only the large bays, the Bay of Biscay
        // among them.
        NameClass.Sea or NameClass.Bay => new(0, LabelPriority.Place, LabelLook.WaterName),
        // An archipelago has a hundred to a tile.
        NameClass.Strait => new(10, LabelPriority.Place, LabelLook.WaterName),
        NameClass.Park => new(11, LabelPriority.Place, LabelLook.MapName, Most: 20),
        NameClass.Airport => new(10, LabelPriority.Place, LabelLook.MapName, Most: 20),
        NameClass.Dock => new(15, LabelPriority.Place, LabelLook.MapName),
        NameClass.River => new(9, LabelPriority.Place, LabelLook.WaterName, Most: 20),
        NameClass.Village => new(11, LabelPriority.Place, LabelLook.MapName),
        // Few of the quarters of a city: they say little to a boat.
        NameClass.Suburb => new(13, LabelPriority.Place, LabelLook.MapName, Most: 20),
        NameClass.Canal => new(13, LabelPriority.Place, LabelLook.WaterName),
        NameClass.Hamlet => new(14, LabelPriority.Place, LabelLook.MapName, Most: 20),
        NameClass.Brook => new(14, LabelPriority.Place, LabelLook.WaterName, Most: 8),
        NameClass.FerryTerminal => new(16, LabelPriority.Place, LabelLook.MapName),
        NameClass.Lake => new(14, LabelPriority.Place, LabelLook.WaterName),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "no name class"),
    };
}
