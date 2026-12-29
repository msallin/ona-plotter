using System.Globalization;

namespace OnaPlotter.Utilities;

/// <summary>What the helm can choose for the server's track, in the short form
/// the settings and the links to History have. The windows of History and Stats
/// are <see cref="HistoryWindow.Presets"/>.</summary>
public static class TrackChoices
{
    /// <summary>The time between two points, finest first: one second for the
    /// tacks of an afternoon, four hours for a window of a season.</summary>
    public static IReadOnlyList<(string Value, string Label)> Resolutions { get; } =
    [
        ("1s", "1 s (tacks)"),
        ("30s", "30 s"),
        ("1m", "1 m"),
        ("5m", "5 m"),
        ("15m", "15 m"),
        ("30m", "30 m"),
        ("1h", "1 h"),
        ("4h", "4 h (season review)"),
    ];

    /// <summary>What "all" asks for: the History API knows no "everything",
    /// so a span longer than any cruise.</summary>
    public static readonly TimeSpan Everything = TimeSpan.FromDays(36500);

    /// <summary>The time a chosen window or resolution stands for: "30s",
    /// "15m", "4h", "7d", "all"; <paramref name="fallback"/>, the setting's
    /// default, for anything else.</summary>
    public static TimeSpan SpanOf(string choice, TimeSpan fallback)
    {
        if (choice == "all") return Everything;
        // A ushort, as no choice comes near it and no TimeSpan overflows.
        if (choice.Length < 2
            || !ushort.TryParse(choice.AsSpan(0, choice.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out ushort n)
            || n == 0) return fallback;
        return choice[^1] switch
        {
            's' => TimeSpan.FromSeconds(n),
            'm' => TimeSpan.FromMinutes(n),
            'h' => TimeSpan.FromHours(n),
            'd' => TimeSpan.FromDays(n),
            _ => fallback,
        };
    }
}
