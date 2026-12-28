namespace OnaPlotter.Engine.Render;

/// <summary>The look a chart is drawn in (<see cref="ChartTheme.Kind"/>): which
/// palettes, mark colours and label looks it takes.</summary>
public enum ChartThemeKind
{
    Dark,
    Light,
    HighContrast,
    Night,
}

public static class ChartThemeKinds
{
    /// <summary>The look as <c>data-chart-theme</c> names it, on the canvas
    /// and on what shows its colours.</summary>
    public static string CssName(this ChartThemeKind kind) => kind switch
    {
        ChartThemeKind.Dark => "dark",
        ChartThemeKind.Light => "light",
        ChartThemeKind.HighContrast => "high-contrast",
        ChartThemeKind.Night => "night",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown chart theme"),
    };
}
