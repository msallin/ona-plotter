namespace OnaPlotter.Components.Map;

/// <summary>How tightly the relative-plot legend is set.</summary>
public enum LegendDensity
{
    Normal,
    Dense,
    Denser,
}

/// <summary>
/// How the relative-plot legend fits its budget of
/// <see cref="MaxLines"/> lines under the title. MOB and beacon lines
/// (priority) are always shown; the other lines (scale, warnings) show as
/// far as the budget allows and the rest fold into one "+N more" line. When
/// the priority lines alone pass the budget the font shrinks instead (one
/// step past <see cref="MaxLines"/>, a second past twice that), never a
/// MOB or beacon hidden.
/// <code>
/// 1 MOB, 3 others  -> all shown, normal
/// 4 MOBs, 3 others -> 1 other shown, "+2 more", normal (6 lines)
/// 8 MOBs, 3 others -> no other, "+3 more", dense (9 lines)
/// </code>
/// </summary>
public readonly record struct LegendPlan(int ShownSecondary, int Hidden, LegendDensity Density)
{
    /// <summary>Lines under the title at the normal size.</summary>
    public const int MaxLines = 6;

    public static LegendPlan For(int priority, int secondary)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(priority);
        ArgumentOutOfRangeException.ThrowIfNegative(secondary);
        if (priority + secondary <= MaxLines) return new LegendPlan(secondary, 0, LegendDensity.Normal);
        // One line goes to "+N more".
        int shown = Math.Max(0, MaxLines - 1 - priority);
        int hidden = secondary - shown;
        // With fewer priority lines than that, the others and "+N more" fill the budget.
        int lines = Math.Max(priority, MaxLines - 1) + (hidden > 0 ? 1 : 0);
        var density = lines <= MaxLines ? LegendDensity.Normal
            : lines <= 2 * MaxLines ? LegendDensity.Dense
            : LegendDensity.Denser;
        return new LegendPlan(shown, hidden, density);
    }
}
