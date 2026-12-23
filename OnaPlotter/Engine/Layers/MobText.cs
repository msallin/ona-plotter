using System.Globalization;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// The texts of an active MOB's chart labels, after the Leaflet chart's
/// (<c>waypointLayer.js</c>):
/// <list type="bullet">
/// <item>the pin label beside the marker, the time it was raised (the helm's
/// local clock), how long ago and where: <c>"MOB 14:32:07 T+3m\n47.50000°N
/// 8.50000°E"</c>;</item>
/// <item>the label halfway along the line from the boat, the bearing to the
/// casualty and its distance: <c>"123°T / 0.45 nm"</c>. The bearing carries
/// its reference, as every direction the app shows does (Leaflet writes a
/// bare <c>°</c>), and it is true: the engine has no variation to give a
/// magnetic one.</item>
/// </list>
/// The elapsed time steps every <see cref="SecondsStep"/> under a minute
/// (the Leaflet label refreshes every 10 s), then by the minute, so a label
/// changes, and allocates its new text, a few times a minute at most.
/// </summary>
public static class MobText
{
    /// <summary>The elapsed time's step under a minute, seconds.</summary>
    public const int SecondsStep = 10;

    /// <summary>Longest bearing text <see cref="TryWriteBearing"/> writes:
    /// <c>"359°T / 99999.99 nm"</c> and some.</summary>
    public const int MaxBearingChars = 32;

    /// <summary>The elapsed time the pin label shows for
    /// <paramref name="seconds"/> since the MOB was raised, in whole seconds:
    /// a multiple of <see cref="SecondsStep"/> under a minute, of 60 from
    /// then on; a time before the raise (a clock that disagrees) shows 0.
    /// Example: 59.9 s shows 50; 125 s shows 120.</summary>
    public static long ShownSeconds(double seconds)
    {
        if (!(seconds > 0)) return 0;
        long s = seconds >= long.MaxValue ? long.MaxValue : (long)seconds;
        return s < 60 ? s - s % SecondsStep : s - s % 60;
    }

    /// <summary>The next elapsed time, in seconds since the raise, at which
    /// the shown value steps from <paramref name="shownSeconds"/>.
    /// Example: 50 steps at 60; 120 at 180.</summary>
    public static long NextStepSeconds(long shownSeconds)
    {
        long s = Math.Max(0, shownSeconds);
        return s < 60 ? s + SecondsStep : s + 60;
    }

    /// <summary><c>format.js</c> <c>mobElapsed</c> for a
    /// <see cref="ShownSeconds"/> value: <c>T+10s</c>, <c>T+3m</c>,
    /// <c>T+1h5m</c>.</summary>
    public static string Elapsed(long shownSeconds)
    {
        long s = Math.Max(0, shownSeconds);
        if (s < 60) return string.Create(CultureInfo.InvariantCulture, $"T+{s}s");
        long min = s / 60;
        if (min < 60) return string.Create(CultureInfo.InvariantCulture, $"T+{min}m");
        return string.Create(CultureInfo.InvariantCulture, $"T+{min / 60}h{min % 60}m");
    }

    /// <summary>The time a MOB was raised, as the pin label shows it: the
    /// helm's local clock, <c>HH:mm:ss</c>.</summary>
    public static string ClockOf(DateTimeOffset raisedAt, TimeZoneInfo localZone) =>
        TimeZoneInfo.ConvertTime(raisedAt, localZone).ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>The pin label: the bold title line (raised, elapsed), then
    /// the casualty's position (<see cref="Format.LatLonDms"/>).</summary>
    public static string Pin(string clock, long shownSeconds, string position) =>
        string.Create(CultureInfo.InvariantCulture, $"MOB {clock} {Elapsed(shownSeconds)}\n{position}");

    /// <summary>
    /// Writes the line label, <c>"123°T / 0.45 nm"</c>, into
    /// <paramref name="destination"/> without allocating: the true bearing
    /// from the boat to the casualty in whole degrees (0 to 359) and the
    /// distance to two decimals. The caller compares the characters with
    /// the text it shows and allocates a new string only when they differ.
    /// False when <paramref name="destination"/> is too short
    /// (<see cref="MaxBearingChars"/> always fits).
    /// </summary>
    public static bool TryWriteBearing(Span<char> destination, double bearingDeg, double distanceNm, out int written)
    {
        int degrees = (int)Math.Round(double.IsFinite(bearingDeg) ? bearingDeg : 0, MidpointRounding.AwayFromZero) % 360;
        if (degrees < 0) degrees += 360;
        double nm = double.IsFinite(distanceNm) ? Math.Max(0, distanceNm) : 0;
        // Each part on its own: an interpolated double with a format boxes
        // on the span handler's path.
        written = 0;
        if (!degrees.TryFormat(destination, out int n, default, CultureInfo.InvariantCulture)
            || !Append(destination, ref n, "°T / ")
            || !nm.TryFormat(destination[n..], out int m, "F2", CultureInfo.InvariantCulture))
            return false;
        n += m;
        if (!Append(destination, ref n, " nm")) return false;
        written = n;
        return true;
    }

    private static bool Append(Span<char> destination, ref int at, string text)
    {
        if (!text.AsSpan().TryCopyTo(destination[at..])) return false;
        at += text.Length;
        return true;
    }
}
