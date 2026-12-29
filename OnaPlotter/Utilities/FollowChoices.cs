namespace OnaPlotter.Utilities;

/// <summary>
/// What the helm may choose for a chart that follows the boat. The settings
/// take only these (a stored value past the ends reads as the nearest one, any
/// other that is none of them as the default) and the Settings page offers them.
/// </summary>
public static class FollowChoices
{
    /// <summary>The look-ahead when the helm has chosen none, percent.</summary>
    public const int DefaultLookAheadPercent = 25;

    /// <summary>How far the boat is moved astern from the middle of the free
    /// chart, percent of its height or width; 0 is off.</summary>
    public static IReadOnlyList<int> LookAheadPercents { get; } = [0, 15, 25, 35];

    /// <summary>How long after a pan the chart follows the boat again,
    /// seconds; 0, the default, is never.</summary>
    public static IReadOnlyList<int> ResumeSeconds { get; } = [0, 10, 20, 30, 60, 120];

    /// <summary><paramref name="seconds"/>, or never when it is not one of
    /// <see cref="ResumeSeconds"/>.</summary>
    public static int Resume(int seconds) => ResumeSeconds.Contains(seconds) ? seconds : 0;

    /// <summary><paramref name="percent"/>, or the default when it is not one
    /// of <see cref="LookAheadPercents"/>.</summary>
    public static int LookAhead(int percent) =>
        LookAheadPercents.Contains(percent) ? percent : DefaultLookAheadPercent;
}
