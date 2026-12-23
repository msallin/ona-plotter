namespace OnaPlotter.Utilities;

/// <summary>
/// What an autopilot state (<c>steering.autopilot.state</c>) says about who
/// steers. The names are the pilot plugins' own, so a name nobody listed
/// counts as steering:
/// <code>
/// "standby", "disabled"         idle: nobody but the helm steers
/// "off-line"                    the server can't reach the pilot, which may well be steering
/// "auto", "wind", "route", ...  steers
/// </code>
/// </summary>
public static class AutopilotStates
{
    public const string Standby = "standby";

    public static bool IsStandby(string? state) => Is(state, Standby);

    /// <summary>The pilot says it isn't steering.</summary>
    public static bool IsIdle(string? state) => IsStandby(state) || Is(state, "disabled");

    /// <summary>The server lost the pilot (the Autopilot API's
    /// <c>off-line</c>).</summary>
    public static bool IsOffline(string? state) => Is(state, "off-line") || Is(state, "offline");

    /// <summary>The pilot steers the boat, as far as it says.</summary>
    public static bool IsSteering(string? state) =>
        !string.IsNullOrEmpty(state) && !IsIdle(state) && !IsOffline(state);

    /// <summary>It holds a heading.</summary>
    public static bool IsAuto(string? state) => Is(state, "auto");

    /// <summary>It holds an apparent wind angle.</summary>
    public static bool IsWind(string? state) => Is(state, "wind");

    /// <summary>Whether <paramref name="state"/> is <paramref name="name"/>:
    /// plugins differ in case.</summary>
    public static bool Is(string? state, string name) =>
        string.Equals(state, name, StringComparison.OrdinalIgnoreCase);
}
