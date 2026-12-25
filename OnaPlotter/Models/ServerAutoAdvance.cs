using System.Text.Json;

namespace OnaPlotter.Models;

/// <summary>When a Signal K server moves an active route on by itself.
/// <para>When adding a mode: its wire name in
/// <see cref="ServerAutoAdvance.Parse"/> and
/// <see cref="ServerAutoAdvance.WireName"/>, and its label in
/// <c>RouteAdvanceCard</c>.</para></summary>
public enum RouteAdvanceMode
{
    /// <summary>Never: the helm, or a plotter, moves it on.</summary>
    Off,
    /// <summary>Inside the arrival circle; never without one.</summary>
    ArrivalCircle,
    /// <summary>The waypoint's perpendicular is passed.</summary>
    Perpendicular,
    /// <summary>Whichever of the two comes first.</summary>
    Either,
}

/// <summary>
/// What the server's course tells about moving routes on
/// (<c>navigation.course.autoAdvance</c>). A server without the setting never
/// does it. Told by the setting, never by the server's version.
/// </summary>
public sealed record ServerAutoAdvance
{
    /// <summary>The server has no such setting.</summary>
    public static readonly ServerAutoAdvance Absent = new(null, null);

    private static readonly ServerAutoAdvance Off = Known(RouteAdvanceMode.Off);
    private static readonly ServerAutoAdvance ArrivalCircle = Known(RouteAdvanceMode.ArrivalCircle);
    private static readonly ServerAutoAdvance Perpendicular = Known(RouteAdvanceMode.Perpendicular);
    private static readonly ServerAutoAdvance Either = Known(RouteAdvanceMode.Either);

    private ServerAutoAdvance(RouteAdvanceMode? mode, string? raw) => (Mode, Raw) = (mode, raw);

    private static ServerAutoAdvance Known(RouteAdvanceMode mode) => new(mode, WireName(mode));

    /// <summary>Null for a value this app does not know, and without the
    /// setting.</summary>
    public RouteAdvanceMode? Mode { get; }

    /// <summary>The value as sent; null without the setting.</summary>
    public string? Raw { get; }

    /// <summary>The server has the setting, whatever its value.</summary>
    public bool IsPresent => Raw is not null;

    /// <summary>The server moves routes on, so nobody else may. True for a
    /// value this app does not know as well: two that move a route on can skip
    /// a waypoint.</summary>
    public bool AdvancesRoutes => IsPresent && Mode != RouteAdvanceMode.Off;

    /// <summary>The setting on a server that moves routes on by
    /// <paramref name="mode"/>.</summary>
    public static ServerAutoAdvance Of(RouteAdvanceMode mode) => Parse(WireName(mode));

    /// <summary>The setting by its value on the wire.</summary>
    public static ServerAutoAdvance Parse(string raw) => raw switch
    {
        "off" => Off,
        "arrivalCircle" => ArrivalCircle,
        "perpendicular" => Perpendicular,
        "either" => Either,
        _ => new(null, raw),
    };

    /// <summary>The value on the wire.</summary>
    public static string WireName(RouteAdvanceMode mode) => mode switch
    {
        RouteAdvanceMode.Off => "off",
        RouteAdvanceMode.ArrivalCircle => "arrivalCircle",
        RouteAdvanceMode.Perpendicular => "perpendicular",
        RouteAdvanceMode.Either => "either",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

    /// <summary>
    /// Reads it from the answer to <c>GET .../navigation/course</c>:
    /// <code>
    /// {"activeRoute":null,"autoAdvance":"off"} -> Off
    /// {"activeRoute":null}                     -> Absent
    /// []                                       -> null, no course at all
    /// </code>
    /// </summary>
    public static ServerAutoAdvance? Read(JsonElement course)
    {
        if (course.ValueKind != JsonValueKind.Object) return null;
        if (!course.TryGetProperty("autoAdvance", out var value) || value.ValueKind == JsonValueKind.Null) return Absent;
        return Parse(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText());
    }
}
