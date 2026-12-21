using OnaPlotter.Models;

namespace OnaPlotter.Services.Mob;

/// <summary>
/// The warning toast for a MOB raised without a live fix. The mark goes
/// where the boat last was (or nowhere); the helm must know how far off
/// that can be before searching the water around it.
/// </summary>
public static class MobFixWarning
{
    /// <summary>The toast text, or null with a live fix.</summary>
    /// <example>No fix -> "MOB raised without a GPS fix - use VHF and handheld";
    /// a fix 42 s old -> "MOB marked at the last GPS fix, 42 s old - ...".</example>
    public static string? For(NavigationData data, DateTime nowUtc)
    {
        if (data.Latitude is null || data.Longitude is null)
            return "MOB raised without a GPS fix - use VHF and handheld";
        if (!data.IsPositionStale) return null;
        // A cached fix nobody confirmed (a dead GPS's replay after a
        // fresh load) has no known age: its arrival time is not when it
        // was measured.
        if (!data.IsConfirmed(InstrumentChannel.Position) || data.PositionUpdatedUtc is not DateTime fixUtc)
            return "MOB marked at the last GPS fix, age unknown - the fix is stale; use VHF and handheld";
        int age = Math.Max(0, (int)(nowUtc - fixUtc).TotalSeconds);
        return $"MOB marked at the last GPS fix, {age} s old - the fix is stale; use VHF and handheld";
    }
}
