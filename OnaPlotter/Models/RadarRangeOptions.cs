namespace OnaPlotter.Models;

/// <summary>
/// The ranges, in metres, the helm can pick for a radar, so what is sent
/// to it: ascending, each once.
/// </summary>
public static class RadarRangeOptions
{
    private static readonly int[] GenericLadder =
    [
        50, 100, 250, 500, 1000, 1500, 2000, 3000, 4000, 6000,
        8000, 12000, 16000, 24000, 36000, 48000, 74080,
    ];

    /// <summary>The range control's <c>validValues</c> (what the radar
    /// takes), else <c>supportedRanges</c> (a looser list, of which the
    /// server may refuse some), else a generic ladder until a list is
    /// known. The radar's current range is always among them, so a control
    /// can show and step from it.</summary>
    public static List<int> For(RadarInfo radar, RadarCapabilities? caps)
    {
        IEnumerable<int> ranges =
            caps?.Controls.GetValueOrDefault("range")?.ValidValues is { Length: > 0 } valid ? valid
            : caps?.SupportedRanges is { Length: > 0 } supported ? supported
            : GenericLadder;
        if (radar.Range is int current) ranges = ranges.Append(current);
        return [.. ranges.Distinct().Order()];
    }
}
