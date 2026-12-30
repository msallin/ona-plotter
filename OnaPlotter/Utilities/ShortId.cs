namespace OnaPlotter.Utilities;

/// <summary>A resource id cut to what a helm can read and compare.</summary>
public static class ShortId
{
    private const int Length = 8;

    /// <summary>"3f2a9c1e-77b0-…" gives "3f2a9c1e".</summary>
    public static string Of(string id) => id.Length <= Length ? id : id[..Length];

    /// <summary>What to call a stored resource: its name or title, or the
    /// short id when that is blank.</summary>
    public static string NameOr(string? name, string id) => string.IsNullOrWhiteSpace(name) ? Of(id) : name;
}
