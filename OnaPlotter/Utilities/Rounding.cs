namespace OnaPlotter.Utilities;

/// <summary>
/// Rounding as the browser does it, for figures shown beside or instead of
/// ones JS would print.
/// </summary>
public static class Rounding
{
    /// <summary>
    /// JS <c>Math.round</c>: the nearest integer, a half rounding toward
    /// +∞ (2.5 -> 3, -2.5 -> -2). <c>x - floor(x)</c> is exact for every
    /// double, so this is exact where <c>Math.Floor(x + 0.5)</c> is not
    /// (0.49999999999999994 + 0.5 rounds up to 1 in binary).
    /// </summary>
    public static double HalfUp(double x)
    {
        double floor = Math.Floor(x);
        return x - floor >= 0.5 ? floor + 1 : floor;
    }

    /// <summary>
    /// The value to print with "F0" .. "F2" so a non-negative
    /// <paramref name="x"/> reads as JS <c>toFixed</c> prints it. Both round
    /// the exact binary value, except on an exact tie: there .NET rounds half
    /// to even and toFixed rounds up (2.5 -> "2" against "3"). A tie is
    /// replaced by the value it rounds up to.
    /// <code>(2.5, 0) -> 3    (0.25, 1) -> 0.3    (0.15, 1) -> 0.15 (prints "0.1")</code>
    /// </summary>
    /// <param name="x">The value.</param>
    /// <param name="decimals">The decimals it is printed with, 0 to 2.</param>
    /// <exception cref="ArgumentOutOfRangeException">Other decimals.</exception>
    public static double ToFixed(double x, int decimals)
    {
        // Half steps per unit: 2 * 10^decimals.
        double halves = decimals switch
        {
            0 => 2,
            1 => 20,
            2 => 200,
            _ => throw new ArgumentOutOfRangeException(nameof(decimals), decimals, "0 to 2 decimals"),
        };
        // A tie is where x * halves is exactly an odd integer, which the fused
        // multiply-add tells without rounding (the double 0.15 is a hair below
        // 0.15, so 0.15 * 20 rounds to 3 but is not exactly 3).
        double twice = Math.Round(x * halves);
        bool tie = Math.FusedMultiplyAdd(x, halves, -twice) == 0 && twice % 2 == 1;
        return tie ? (twice + 1) / halves : x;
    }
}
