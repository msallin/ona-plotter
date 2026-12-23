namespace OnaPlotter.Utilities;

/// <summary>
/// The doubling backoff ladder, as one pure function: level 1 waits
/// <c>baseMs</c>, each further level twice the one before, never more than
/// <c>maxMs</c>. Callers keep the level (consecutive failures, failed
/// probes ...) and decide what a capped wait means for them; this only
/// computes the length.
/// </summary>
/// <example>
/// Base 1 s, cap 30 s: levels 1, 2, 3, 4, 5, 6 give 1, 2, 4, 8, 16 and
/// 30 s (32 capped), and every later level 30 s.
/// </example>
public static class Backoff
{
    /// <summary>The wait at <paramref name="level"/> (from 1):
    /// <c>min(maxMs, baseMs · 2^(level - 1))</c>. A level so high that the
    /// doubling overflows to infinity is the cap.</summary>
    public static double Delay(double baseMs, int level, double maxMs) =>
        Math.Min(maxMs, baseMs * Math.Pow(2, level - 1));
}
