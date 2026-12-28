namespace OnaPlotter.Engine.Map.Labels;

/// <summary>
/// How much a label matters when labels collide; the placer places them
/// from the highest value down, so a higher value wins the space. A
/// <see cref="Distress"/> or <see cref="Danger"/> label is never dropped.
/// When adding a priority: insert it at its rank (the numeric order is
/// the placement order), say which labels a source gives it, and decide
/// in <see cref="LabelPriorities.ProtectsSymbol"/> whether its symbol is
/// kept clear of other labels.
/// </summary>
public enum LabelPriority : byte
{
    /// <summary>A lesser name of the map itself: a bay, a village.</summary>
    Place = 0,
    /// <summary>A name of the map a sailor finds the way by: a city, an
    /// island, a marina.</summary>
    PlaceMajor = 1,
    /// <summary>A point of interest: harbours, marinas, fuel.</summary>
    Poi = 2,
    /// <summary>A vessel's name with nothing pressing about it.</summary>
    NamedVessel = 3,
    /// <summary>An aid to navigation.</summary>
    Aton = 4,
    /// <summary>The own ship.</summary>
    OwnShip = 5,
    /// <summary>A target the helm is warned about (a CPA warning).</summary>
    Warn = 6,
    /// <summary>A target the helm must see: a CPA alarm. Always placed,
    /// even over other labels.</summary>
    Danger = 7,
    /// <summary>Someone in the water or a vessel calling for help: a SART,
    /// an AIS MOB or EPIRB beacon, an active MOB. Placed before every
    /// Danger label, so in a crowd of alarms a new MOB still gets the
    /// first clear place; never dropped.</summary>
    Distress = 8,
}

/// <summary>
/// Where a label's box sits relative to its anchor point (the anchor
/// projected to the screen and moved by the candidate's pixel offset).
/// When adding an alignment: add it here and its box rule in the placer.
/// </summary>
public enum LabelAlign : byte
{
    /// <summary>The box starts at the anchor and extends right, centred
    /// on it vertically: a name to the right of an icon.</summary>
    Right = 0,
    /// <summary>The box is centred on the anchor.</summary>
    Center = 1,
    /// <summary>The box is centred horizontally with its bottom edge on
    /// the anchor: a chip above a point.</summary>
    Above = 2,
}

/// <summary>
/// How a label is drawn: font, padding, colours and line layout. The
/// placer measures a box by text and look, and the renderer draws it in
/// that look; neither needs to know which layer offered it.
/// When adding a look: add it here, and its font, padding and colours
/// where labels are rasterised.
/// </summary>
public enum LabelLook : byte
{
    /// <summary>The chart-label pill: one line, the 11 px label font. Vessel,
    /// AtoN and POI names.</summary>
    Name = 0,
    /// <summary>A CPA chip with the alarm border: the title in bold on
    /// the first line, the figures on the second (the 11 px chip
    /// font).</summary>
    CpaDanger = 1,
    /// <summary>A CPA chip with the warning border, laid out as
    /// <see cref="CpaDanger"/>.</summary>
    CpaWarn = 2,
    /// <summary>The own COG vector's tip label: a dark 10 px pill with light
    /// blue ink, the same in every theme.</summary>
    Vector = 3,
    /// <summary>A distance ring's label:
    /// 10 px bold ink, no box.</summary>
    RangeRing = 4,
    /// <summary>An inner radar range ring's label:
    /// 10 px weight 500 in <c>--map-radar-ring-label</c>, no box.</summary>
    RadarRing = 5,
    /// <summary>The outer (active) radar ring's label: 11 px bold in
    /// <c>--map-radar-ring-label-active</c>, no box.</summary>
    RadarRingActive = 6,
    /// <summary>The active route's next-waypoint label: 11 px semibold
    /// on the bearing colour, the same in every type size.</summary>
    RouteWaypoint = 7,
    /// <summary>The number in an edit handle:
    /// 11 px bold on the handle's colour, no box.</summary>
    EditNumber = 8,
    /// <summary>A measured leg's label and a drag's distance: 11.5 px in the
    /// app's ink on a bordered panel.</summary>
    Measure = 9,
    /// <summary>The length of a leg of the route being edited: 10.5 px on a
    /// small bordered panel.</summary>
    RouteLeg = 10,
    /// <summary>A city of the map itself: larger than
    /// <see cref="MapName"/>.</summary>
    MapCity = 11,
    /// <summary>Another name on the map's land: no box, dark ink in a light
    /// halo.</summary>
    MapName = 12,
    /// <summary>A name on the map's water: italic, in the ink of the
    /// water.</summary>
    WaterName = 13,
    /// <summary>The drift beside the arrow of a current: no box, in the ink
    /// and the halo of the arrow.</summary>
    Drift = 14,
}

/// <summary>The set of <see cref="LabelLook"/> values: a look is valid when
/// below <see cref="Count"/>. Adding a look moves it here, in one place.</summary>
public static class LabelLookSet
{
    public const int Count = (int)LabelLook.Drift + 1;

    /// <summary>The first ones are of labels on the chart; those from here on
    /// only the names of the map itself and other lower labels have, which are
    /// left out where they cannot be drawn and need no stand-in.</summary>
    public const int FirstOfMap = (int)LabelLook.MapCity;
}

/// <summary>
/// One label a layer would like on the chart. The placer decides which
/// candidates fit and where their boxes go; the source only says what,
/// where and how important.
///
/// <para><b>Symbol-only.</b> A candidate with empty <see cref="Text"/> and
/// a <see cref="SymbolSizePx"/> above 0 places no text: it reserves the
/// symbol at its anchor (a Danger marker whose name is not shown, a buoy
/// without a name), so no label it is kept from covers it
/// (<see cref="LabelPriorities"/>).</para>
///
/// <para><b>Fading.</b> A candidate carries no opacity. A layer that fades
/// its symbols (stale AIS targets) fades a placed label with its symbol,
/// mapping the label's key back to the object.</para>
/// </summary>
/// <param name="Key">The label's identity within its source, stable while
/// the labelled thing lives and never reused for another one, so the
/// placer can keep a placement steady across passes and the source can
/// map a placed label back to its object. Opaque to the placer; keys
/// are unique per source, not across sources.</param>
/// <param name="Anchor">Where the label belongs, in world units. X may
/// be any world copy; the placer takes the one the camera shows
/// (<see cref="Geometry.WorldWrap.NearView"/>), unless
/// <see cref="AnchorIsPlaced"/>.</param>
/// <param name="OffsetXPx">Screen-space shift of the anchor in CSS px,
/// right positive, applied after projection. Labels stay upright on a
/// rotated chart, so the offset is along the screen axes.</param>
/// <param name="OffsetYPx">Screen-space shift in CSS px, down positive.</param>
/// <param name="Align">Where the box sits relative to the shifted
/// anchor.</param>
/// <param name="Priority">Rank when boxes collide.</param>
/// <param name="Look">How the label is drawn, and so how big its box is.</param>
/// <param name="Text">What the label says, drawn as given (never parsed as
/// markup). <c>'\n'</c> breaks lines; only the CPA chip looks (title,
/// then figures) and <see cref="LabelLook.Measure"/> use it. Empty for a symbol-only candidate. The same
/// string instance comes back while the text is unchanged.</param>
/// <param name="SymbolSizePx">The side in CSS px of the square symbol
/// (icon, marker) drawn centred on the unshifted <see cref="Anchor"/>, or
/// 0 for none (a label whose anchor is not a symbol). Every emitter states
/// it.</param>
public readonly record struct LabelCandidate(
    long Key,
    WorldPoint Anchor,
    float OffsetXPx,
    float OffsetYPx,
    LabelAlign Align,
    LabelPriority Priority,
    LabelLook Look,
    string Text,
    float SymbolSizePx)
{
    /// <summary>The anchor is in the world copy its layer draws the labelled
    /// thing in, and the label is placed there: for a point of a long line,
    /// which zoomed out may be on screen twice with the line at one of them.
    /// The source offers it again when it draws it in another copy.</summary>
    public bool AnchorIsPlaced { get; init; }

    /// <summary>For a lower label without a symbol of its own: where a label
    /// placed before this pass has its place, it goes so many CSS px up, or down if
    /// that is taken too, before it is dropped; 0 for a label that has one
    /// place.</summary>
    public float AsideYPx { get; init; }

    /// <summary>A symbol-only candidate (see the remarks): no text, no
    /// offset, the symbol of <paramref name="symbolSizePx"/> at
    /// <paramref name="anchor"/>.</summary>
    public static LabelCandidate SymbolOnly(long key, WorldPoint anchor, LabelPriority priority, float symbolSizePx) =>
        new(key, anchor, 0, 0, LabelAlign.Center, priority, LabelLook.Name, "", symbolSizePx);
}

/// <summary>
/// A layer that offers labels to the placer. The placer reads every
/// source's candidates whenever it places: the Danger prefix
/// (<see cref="DangerCount"/>) in every frame in which the camera's version
/// or any source's <see cref="LabelVersion"/> changed, and all labels at the
/// start of each budgeted pass; it never skips a source. The layer that owns a
/// source brings it up to date (after its data changed and on settle)
/// before the placer runs; the placer never asks a source to rebuild.
/// </summary>
public interface ILabelSource
{
    /// <summary>Changes whenever <see cref="LabelCandidates"/> differs
    /// from what it held at the previous value.</summary>
    long LabelVersion { get; }

    /// <summary>The current candidates. A source lists its more important
    /// candidates first; the placer uses that as the tie-break. Valid
    /// until the source next rebuilds them; the placer copies what it
    /// keeps.</summary>
    ReadOnlySpan<LabelCandidate> LabelCandidates { get; }

    /// <summary>
    /// How many of <see cref="LabelCandidates"/>, from the start, the
    /// per-frame Danger stage reads: the prefix must hold every Distress and
    /// Danger candidate and every candidate whose symbol is protected
    /// (<see cref="LabelPriorities.ProtectsSymbol"/> with a symbol size), and
    /// may hold others (they cost a longer scan). The stage reads nothing
    /// after it, so a busy harbour's names cost it nothing; a protected
    /// candidate after it is counted invalid
    /// (<see cref="LabelPlacer.InvalidCount"/>) and not placed. Changes
    /// with <see cref="LabelVersion"/>.
    /// </summary>
    int DangerCount { get; }
}
