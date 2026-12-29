namespace OnaPlotter.Models;

/// <summary>
/// Numeric values of the Radar API <c>power</c> control as mayara
/// publishes them (the control's own <c>descriptions</c> map): 0 Off,
/// 1 Standby, 2 Transmit, 3 Preparing, 4 Fault. Only Standby and
/// Transmit are settable by the operator; the others are radar-internal
/// states.
/// </summary>
public enum RadarPower
{
    Off = 0,
    Standby = 1,
    Transmit = 2,
    Preparing = 3,
    Fault = 4,
}

/// <summary>
/// Maps a raw <c>power</c> value onto the Radar API status names the
/// <c>/state</c> endpoint reports, so a status learnt from the stream
/// and one read over REST compare equal. Mirrors the mayara plugin's
/// <c>radar-provider.ts</c>: Preparing is the spec's <c>warming</c>,
/// Fault has no spec equivalent and reads as <c>off</c> (the radar is
/// not usable).
/// </summary>
public static class RadarStatus
{
    public const string Off = "off";
    public const string Standby = "standby";
    public const string Transmit = "transmit";
    public const string Warming = "warming";
    /// <summary>A provider's own name for <see cref="Warming"/>, which
    /// some servers pass through.</summary>
    public const string Preparing = "preparing";

    public static bool IsTransmitting(string? status) => Is(status, Transmit);

    public static bool IsWarming(string? status) => Is(status, Warming) || Is(status, Preparing);

    public static bool IsOff(string? status) => Is(status, Off);

    private static bool Is(string? status, string name) =>
        string.Equals(status, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Status for a power value, or null for a value outside
    /// the enum (no usable reading, never a confident "off").</summary>
    public static string? FromPower(int power) => power switch
    {
        (int)RadarPower.Off => Off,
        (int)RadarPower.Standby => Standby,
        (int)RadarPower.Transmit => Transmit,
        (int)RadarPower.Preparing => Warming,
        (int)RadarPower.Fault => Off,
        _ => null,
    };
}
