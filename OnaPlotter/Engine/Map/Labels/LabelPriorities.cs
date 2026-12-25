namespace OnaPlotter.Engine.Map.Labels;

/// <summary>Placement rules that hang off <see cref="LabelPriority"/>.</summary>
public static class LabelPriorities
{
    /// <summary>Number of priorities (the highest value plus one); the
    /// placer sizes its sort buckets from it.</summary>
    public const int Count = (int)LabelPriority.Distress + 1;

    /// <summary>
    /// Whether a label is placed by the per-frame Danger stage and never
    /// dropped (Distress first, then Danger), rather than by the budgeted
    /// pass that drops what collides.
    /// </summary>
    public static bool IsNeverDropped(this LabelPriority priority) =>
        priority is LabelPriority.Distress or LabelPriority.Danger;

    /// <summary>
    /// Whether a candidate's symbol (<see cref="LabelCandidate.SymbolSizePx"/>)
    /// is reserved before any label is placed, so no other label covers it.
    /// Danger symbols (a MOB, a SART, a CPA alarm target) and the own boat
    /// are what the helm must always see. An aid to navigation's is kept off
    /// the lower labels only (<see cref="KeepsSymbolFromLower"/>); every other
    /// symbol is left to be overlapped, since protecting each would drop most
    /// labels in a crowded harbour.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">An undefined priority.</exception>
    public static bool ProtectsSymbol(this LabelPriority priority) => priority switch
    {
        LabelPriority.Distress or LabelPriority.Danger or LabelPriority.OwnShip => true,
        LabelPriority.Warn or LabelPriority.Aton or LabelPriority.NamedVessel or LabelPriority.Poi
            or LabelPriority.PlaceMajor or LabelPriority.Place => false,
        _ => throw new ArgumentOutOfRangeException(nameof(priority), priority, "unknown label priority"),
    };

    /// <summary>The highest priority whose labels keep off the symbols of
    /// <see cref="KeepsSymbolFromLower"/>: the marks' own.</summary>
    public const LabelPriority HighestKeptOffMarks = LabelPriority.Aton;

    /// <summary>
    /// Whether a candidate's symbol is kept clear of the labels up to
    /// <see cref="HighestKeptOffMarks"/>, other marks' names included: a name
    /// over a buoy hides what the helm steers by. The labels above never move
    /// or drop for one.
    /// </summary>
    public static bool KeepsSymbolFromLower(this LabelPriority priority) => priority == HighestKeptOffMarks;
}
