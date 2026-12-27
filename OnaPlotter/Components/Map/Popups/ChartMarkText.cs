using System.Globalization;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Map.Popups;

/// <summary>What the popup of a chart's marks shows: the title and the kind as
/// an AtoN's popup has them, rows of label and value, and where it is
/// from.</summary>
public sealed record ChartMarkContent(string Title, string? Subtitle, IReadOnlyList<(string Label, string Value)> Rows, string Source);

/// <summary>
/// The texts of the popup of a chart's marks, in the helm's units. The codes are
/// S-57's; a code nobody knows says nothing, but for a colour, which is
/// "unknown colour". No text says that anything is safe or clear: a hazard's
/// depth is what the chart has, cut off as on the chart, or "unknown".
/// </summary>
public static class ChartMarkText
{
    private const int PartlyObscured = 8, Obscured = 7, DepthUnknown = 2;

    // QUASOU: what makes a depth less than surveyed.
    private static readonly string?[] DepthQualities =
    [
        null, null, "chart says depth unknown", "doubtful", "unreliable", null, null, "least depth unknown", "reported, not surveyed",
        "reported, not confirmed",
    ];

    // LITVIS.
    private static readonly string?[] Visibilities =
    [
        null, "high intensity", "low intensity", "faint", "intensified", "unintensified", "deliberately restricted", "obscured",
        "partially obscured",
    ];

    private static readonly string?[] Colours =
        [null, "white", "black", "red", "green", "blue", "yellow", "grey", "brown", "amber", "violet", "orange", "magenta", "pink"];

    private static readonly string?[] Patterns =
        [null, "horizontal stripes", "vertical stripes", "diagonal stripes", "squares", "stripes", "border stripe"];

    private static readonly string?[] Rhythms =
    [
        null, "fixed", "flashing", "long flashing", "quick flashing", "very quick flashing", "ultra quick flashing", "isophase",
        "occulting", "interrupted quick flashing", "interrupted very quick flashing", "interrupted ultra quick flashing",
        "Morse code", "fixed and flashing", "flashing and long flashing", "occulting and flashing", "fixed and long flashing",
        "occulting alternating", "long flashing alternating", "flashing alternating", "group alternating", null, null, null,
        null, "quick and long flashing", "very quick and long flashing", "ultra quick and long flashing", "alternating",
        "fixed and alternating flashing",
    ];

    private static readonly string?[] Statuses =
    [
        null, "permanent", "occasional", "recommended", "not in use", "periodic", "reserved", "temporary", "private", "mandatory",
        null, "extinguished", "illuminated", "historic", "public", "synchronized", "watched", "unwatched", "existence doubtful",
    ];

    private static readonly string?[] WaterLevels =
        [null, "shows at high water", "always dry", "always under water", "covers and uncovers", "awash", "floods", "floating"];

    private static readonly string?[] BuoyShapes =
        [null, "conical", "can", "spherical", "pillar", "spar", "barrel", "super-buoy", "ice buoy"];

    private static readonly string?[] BeaconShapes =
        [null, "stake", "withy", "tower", "lattice", "pile", "cairn", "buoyant"];

    private static readonly string?[] TopShapes =
    [
        null, "cone, point up", "cone, point down", "sphere", "two spheres", "cylinder", "board", "X", "upright cross",
        "cube, point up", "two cones, points together", "two cones, bases together", "rhombus", "two cones, points up",
        "two cones, points down", "besom, point up", "besom, point down", "flag", "sphere over rhombus", "square",
        "rectangle, long side across", "rectangle, long side up", "trapezium, wide side down", "trapezium, wide side up",
        "triangle, point up", "triangle, point down", "circle", "two crosses", "T", "triangle over circle",
        "upright cross over circle", "rhombus over circle", "circle over triangle",
    ];

    private static readonly string?[] LateralSides =
        [null, "port hand", "starboard hand", "preferred channel to starboard", "preferred channel to port"];

    private static readonly string?[] Cardinals = [null, "North", "East", "South", "West"];

    private static readonly string?[] Purposes =
    [
        null, "firing danger area", "target", "marker ship", "degaussing range", "barge", "cable", "spoil ground", "outfall",
        "ocean data", "recording", "seaplane anchorage", "recreation zone", "private", "mooring", "large navigational buoy",
        "leading", "measured distance", "notice", "traffic separation", "anchoring prohibited", "berthing prohibited",
        "overtaking prohibited", "two-way traffic prohibited", "reduced wake", "speed limit", "stop", "general warning",
        "sound ship's siren", "restricted vertical clearance", "maximum draught", "restricted horizontal clearance",
        "strong current", "berthing permitted", "overhead power cable", "channel edge gradient", "telephone", "ferry crossing",
        "marine traffic lights", "pipeline", "anchorage", "clearing mark", "control", "diving", "refuge beacon", "foul ground",
        "yachting", "heliport", "GPS", "seaplane landing", "entry prohibited", "work in progress", "unknown purpose", "wellhead",
        "channel separation", "marine farm", "artificial reef",
    ];

    private static readonly string?[] LightCategories =
    [
        null, "directional", null, null, "leading", "aero", "air obstruction", "fog detector", "flood", "strip", "subsidiary",
        "spotlight", "front", "rear", "lower", "upper", "moiré effect", "emergency", "bearing", "horizontally disposed",
        "vertically disposed",
    ];

    private static readonly string?[] Wrecks =
    [
        null, "not dangerous by the chart", "dangerous wreck", "remains of a wreck", "masts showing", "hull or superstructure showing",
    ];

    private static readonly string?[] Obstructions =
    [
        null, "snag or stump", "wellhead", "diffuser", "crib", "fish haven", "foul area", "foul ground", "ice boom",
        "ground tackle", "boom",
    ];

    /// <summary>The title: the name, else the kind of the first mark.</summary>
    public static string TitleOf(IReadOnlyList<ChartMarkFacts> marks) => NameOf(marks) ?? KindOf(marks[0]);

    public static ChartMarkContent Of(IReadOnlyList<ChartMarkFacts> marks, UnitSystem units)
    {
        ArgumentNullException.ThrowIfNull(marks);
        ArgumentNullException.ThrowIfNull(units);
        var first = marks[0];
        string? name = NameOf(marks);
        string? category = IsHazard(first) ? HazardCategory(first) : null;
        var rows = new List<(string, string)>();
        for (int i = 0; i < marks.Count; i++)
        {
            var mark = marks[i];
            if (IsLight(mark)) Light(rows, mark, units);
            else if (IsTop(mark)) Top(rows, mark);
            else
            {
                // A further buoy, beacon or hazard of the place.
                if (i > 0) rows.Add(("Also", mark.Name is { } other ? $"{other}, {Lower(KindOf(mark))}" : KindOf(mark)));
                if (IsHazard(mark))
                {
                    if (i > 0 && HazardCategory(mark) is { } kind) rows.Add(("Kind", kind));
                    Hazard(rows, mark, units);
                }
                else Aid(rows, mark);
            }
            Told(rows, mark);
        }
        // Under a name the kind, and a hazard's category, which alone says enough
        // where the kind is the title.
        string? subtitle = name is null ? category : With(KindOf(first), category is null ? null : Lower(category));
        // Only depths are at chart datum: a light's height is above high water.
        string source = "From the chart";
        foreach (var mark in marks)
            if (mark.DepthM is not null || mark.SoundingM is not null) source = "From the chart, depths at chart datum";
        return new ChartMarkContent(name ?? KindOf(first), subtitle, rows, source);
    }

    // The name of the first mark, or of what stands on it.
    private static string? NameOf(IReadOnlyList<ChartMarkFacts> marks)
    {
        foreach (var mark in marks)
            if (IsHazard(mark) == IsHazard(marks[0]) && !string.IsNullOrWhiteSpace(mark.Name)) return mark.Name;
        return null;
    }

    private static bool IsHazard(ChartMarkFacts mark) => mark.Symbol >= S57Shape.WreckDeep;

    private static bool IsLight(ChartMarkFacts mark) => mark.Symbol is >= S57Shape.FlareWhite and <= S57Shape.FlareOther;

    private static bool IsTop(ChartMarkFacts mark) => mark.Symbol is >= S57Shape.TopTriangleUp and <= S57Shape.TopBoard;

    private static string KindOf(ChartMarkFacts mark) => mark.Class switch
    {
        S57Class.BoyLat => With("Lateral buoy", Of(LateralSides, mark.Category)),
        S57Class.BcnLat => With("Lateral beacon", Of(LateralSides, mark.Category)),
        S57Class.BoyCar => Of(Cardinals, mark.Category) is { } side ? $"{side} cardinal buoy" : "Cardinal buoy",
        S57Class.BcnCar => Of(Cardinals, mark.Category) is { } side ? $"{side} cardinal beacon" : "Cardinal beacon",
        S57Class.BoyIsd => "Isolated danger buoy",
        S57Class.BcnIsd => "Isolated danger beacon",
        S57Class.BoySaw => "Safe water buoy",
        S57Class.BcnSaw => "Safe water beacon",
        S57Class.BoySpp => With("Special purpose buoy", AllOf(Purposes, mark.Category)),
        S57Class.BcnSpp => With("Special purpose beacon", AllOf(Purposes, mark.Category)),
        S57Class.BoyInb => "Installation buoy",
        S57Class.MorFac => "Mooring buoy",
        S57Class.LitFlt => "Light float",
        S57Class.LitVes => "Light vessel",
        S57Class.DayMar => "Daymark",
        S57Class.TopMar => "Topmark",
        S57Class.Lights => "Light",
        S57Class.Wrecks => "Wreck",
        S57Class.Obstrn => "Obstruction",
        S57Class.UwtRoc => "Rock",
        // A mark the tile kept no facts of.
        _ => mark.Symbol switch
        {
            S57Shape.WreckDeep or S57Shape.WreckDanger or S57Shape.WreckShowing => "Wreck",
            S57Shape.RockDeep or S57Shape.RockDanger or S57Shape.RockAwash or S57Shape.RockCovers or S57Shape.RockDry => "Rock",
            S57Shape.ObstructionDeep or S57Shape.ObstructionDanger or S57Shape.ObstructionCovers or S57Shape.ObstructionDry
                => "Obstruction",
            S57Shape.AreaDepth => "Wreck or obstruction",
            _ when IsLight(mark) => "Light",
            _ when IsTop(mark) => "Topmark",
            S57Shape.Stake or S57Shape.Tower => "Beacon",
            _ => "Buoy",
        },
    };

    private static string? HazardCategory(ChartMarkFacts mark) => mark.Class switch
    {
        S57Class.Wrecks => Capital(Of(Wrecks, mark.Category)),
        S57Class.Obstrn => Capital(Of(Obstructions, mark.Category)),
        _ => null,
    };

    private static void Aid(List<(string, string)> rows, ChartMarkFacts mark)
    {
        if (ColourText(mark) is { } colour) rows.Add(("Colour", Capital(colour)!));
        var shapes = mark.Class is >= S57Class.BcnLat and <= S57Class.BcnSpp ? BeaconShapes : BuoyShapes;
        if (Of(shapes, mark.Shape) is { } shape) rows.Add(("Shape", Capital(shape)!));
    }

    private static void Top(List<(string, string)> rows, ChartMarkFacts mark)
    {
        string? text = Joined(", ", Of(TopShapes, mark.Shape), ColourText(mark));
        // Its status and note, which follow, need a row to stand under.
        if (text is null && (mark.Incomplete || AllOf(Statuses, mark.Status) is not null || !string.IsNullOrWhiteSpace(mark.Note)))
            text = "no details";
        if (text is not null) rows.Add((mark.Class == S57Class.DayMar ? "Daymark" : "Topmark", Capital(text)!));
    }

    // "Flashing (2+1) red, 6 s, 4.6 m, 5 nm".
    private static void Light(List<(string, string)> rows, ChartMarkFacts mark, UnitSystem units)
    {
        // A group of one is a light without groups.
        string? group = mark.Group is "()" or "(1)" or "" ? null : mark.Group;
        string? rhythm = Joined(" ", Of(Rhythms, mark.Rhythm), group, AllOf(Colours, mark.Colours, "unknown colour"));
        string? text = Joined(", ",
            Visibility(mark.Visibility),
            rhythm,
            mark.PeriodS is { } period ? $"{period.ToString("0.#", CultureInfo.InvariantCulture)} s" : null,
            mark.HeightM is { } height ? $"{units.Height.Brief(height)} {units.Height.Symbol} high" : null,
            mark.RangeM is { } range ? $"range {units.Distance.Brief(range)} {units.Distance.Symbol}" : null,
            AllOf(LightCategories, mark.Category));
        rows.Add(("Light", Capital(text) ?? "No details"));
        // S-57 gives the limits of a sector as seen from the water.
        if (mark.SectorFromDeg is { } from && mark.SectorToDeg is { } to)
            rows.Add(("Sector", $"{Degrees(from)} to {Degrees(to)} true, seen from seaward"));
        if (mark.OrientationDeg is { } bearing) rows.Add(("Bearing", $"{Degrees(bearing)} true, seen from seaward"));
    }

    // That a light does not show is told before all else.
    private static string? Visibility(string? list)
    {
        var words = new List<string>();
        foreach (var code in (list ?? "").Split(','))
        {
            if (Of(Visibilities, code) is not { } word) continue;
            words.Insert(Code(code) is Obscured or PartlyObscured ? 0 : words.Count, word);
        }
        return words.Count == 0 ? null : string.Join(", ", words);
    }

    private static string Degrees(double degrees) => degrees.ToString("000.#", CultureInfo.InvariantCulture) + "°";

    private static void Hazard(List<(string, string)> rows, ChartMarkFacts mark, UnitSystem units)
    {
        string shown = mark.DepthM is { } depth ? Depth(depth, units) : "unknown";
        rows.Add(("Depth", shown + Doubts(mark.DepthQuality, hasDepth: mark.DepthM is not null)));
        if (mark.SoundingM is { } sounding)
            rows.Add(("Sounding", $"{Depth(sounding, units)}, {(mark.DepthM is null ? "" : "shallower, ")}beside it"));
        if (Of(WaterLevels, mark.WaterLevel) is { } water) rows.Add(("Water", Capital(water)!));
        if (mark.HeightM is { } height) rows.Add(("Height", $"{units.Height.Brief(height)} {units.Height.Symbol}"));
    }

    // Cut off as on the chart; above chart datum it is a drying height.
    private static string Depth(double meters, UnitSystem units)
    {
        string text = units.Depth.DepthText(meters);
        return units.Depth.DepthFigure(meters).IsDrying
            ? $"dries {text.TrimStart('-')} {units.Depth.Symbol}" : $"{text} {units.Depth.Symbol}";
    }

    private static void Told(List<(string, string)> rows, ChartMarkFacts mark)
    {
        if (AllOf(Statuses, mark.Status) is { } status) rows.Add(("Status", Capital(status)!));
        if (!string.IsNullOrWhiteSpace(mark.Note)) rows.Add(("Note", mark.Note));
        if (mark.Incomplete) rows.Add(("Details", "Incomplete, the chart may say more"));
    }

    private static string? ColourText(ChartMarkFacts mark) =>
        AllOf(Colours, mark.Colours, "unknown colour") is { } colours ? Joined(", ", colours, AllOf(Patterns, mark.Patterns)) : null;

    // What follows a depth, each once; without one, "unknown" says it already.
    private static string Doubts(string? list, bool hasDepth)
    {
        string doubts = "";
        foreach (var code in (list ?? "").Split(','))
            if ((hasDepth || Code(code) != DepthUnknown) && Of(DepthQualities, code) is { } word
                && !doubts.Contains(word, StringComparison.Ordinal))
                doubts += $", {word}";
        return doubts;
    }

    private static int Code(ReadOnlySpan<char> text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int code) ? code : -1;

    private static string? Of(string?[] texts, string? code) =>
        code is not null && Code(code) is int at && at >= 0 && at < texts.Length ? texts[at] : null;

    // The texts of a list of codes such as "3,4,3".
    private static string? AllOf(string?[] texts, string? list, string? unknown = null)
    {
        if (string.IsNullOrEmpty(list)) return null;
        var words = new List<string>();
        foreach (var code in list.Split(','))
            if (Of(texts, code) is { } word) words.Add(word);
            else if (unknown is not null) words.Add(unknown);
        return words.Count == 0 ? null : string.Join(", ", words);
    }

    private static string With(string kind, string? more) => more is null ? kind : $"{kind}, {more}";

    private static string? Joined(string separator, params ReadOnlySpan<string?> parts)
    {
        var there = new List<string>(parts.Length);
        foreach (var part in parts)
            if (!string.IsNullOrEmpty(part)) there.Add(part);
        return there.Count == 0 ? null : string.Join(separator, there);
    }

    private static string? Capital(string? text) =>
        string.IsNullOrEmpty(text) ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static string Lower(string text) => char.ToLowerInvariant(text[0]) + text[1..];
}
