namespace OnaPlotter.Services.Map;

/// <summary>
/// Tells a map that the page's theme classes changed. The layout sets them, and
/// does so after it hears of the setting, so a map that read its colours when
/// the setting changed would have read the old ones.
/// </summary>
public sealed class PageTheme
{
    /// <summary>The page has its classes: colours can be read.</summary>
    public event Action? Applied;

    public void Announce() => Applied?.Invoke();
}
