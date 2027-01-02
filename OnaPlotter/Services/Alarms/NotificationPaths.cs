namespace OnaPlotter.Services.Alarms;

/// <summary>
/// The paths this plotter publishes per target. Every plotter must build the
/// same one: it tells an echo apart and is what another plotter clears by.
/// </summary>
internal static class NotificationPaths
{
    /// <summary>
    /// <paramref name="prefix"/> and <paramref name="suffix"/>, with every
    /// character of the suffix that is not path-safe replaced by '_', so an id
    /// from outside (an AIS URN, a region id) can't extend the hierarchy:
    /// <code>
    /// ("notifications.security.hazard", "region.1:a") -> "notifications.security.hazard.region_1_a"
    /// </code>
    /// </summary>
    public static string ForTarget(string prefix, ReadOnlySpan<char> suffix)
    {
        Span<char> safe = suffix.Length <= 128 ? stackalloc char[suffix.Length] : new char[suffix.Length];
        for (int i = 0; i < suffix.Length; i++)
            safe[i] = Safe(suffix[i]);
        return string.Concat(prefix, ".", safe);
    }

    /// <summary>Whether <paramref name="safe"/> is what <see cref="ForTarget"/>
    /// makes of <paramref name="suffix"/>, without building it: for a match on
    /// every alarm tick.</summary>
    public static bool IsSafeFormOf(ReadOnlySpan<char> safe, ReadOnlySpan<char> suffix)
    {
        if (safe.Length != suffix.Length) return false;
        for (int i = 0; i < suffix.Length; i++)
        {
            if (safe[i] != Safe(suffix[i])) return false;
        }
        return true;
    }

    private static char Safe(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_';
}
