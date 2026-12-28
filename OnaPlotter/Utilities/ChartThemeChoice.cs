namespace OnaPlotter.Utilities;

/// <summary>The theme the helm has chosen for the chart. Night mode wins over
/// every choice.</summary>
public enum ChartThemeChoice
{
    /// <summary>The page's own theme, and the default.</summary>
    SameAsApp,
    Dark,
    Light,
    HighContrast,
}

/// <summary>The choices as a setting.</summary>
/// <remarks>A new choice needs a value above, a line in each switch here and in
/// <c>ChartTheme</c>, and its chip in the Charts section.</remarks>
public static class ChartThemeChoices
{
    public const ChartThemeChoice Default = ChartThemeChoice.SameAsApp;

    /// <summary>The stored text: "app", "dark", "light", "high-contrast".</summary>
    public static string ToSetting(ChartThemeChoice choice) => choice switch
    {
        ChartThemeChoice.SameAsApp => "app",
        ChartThemeChoice.Dark => "dark",
        ChartThemeChoice.Light => "light",
        ChartThemeChoice.HighContrast => "high-contrast",
        _ => throw new ArgumentOutOfRangeException(nameof(choice), choice, null),
    };

    /// <summary>The choice of a stored text; the default for any other.</summary>
    public static ChartThemeChoice Parse(string? setting) => setting switch
    {
        "dark" => ChartThemeChoice.Dark,
        "light" => ChartThemeChoice.Light,
        "high-contrast" => ChartThemeChoice.HighContrast,
        _ => Default,
    };
}
