namespace OnaPlotter.Services.Mob;

/// <summary>
/// The notification paths of MOBs, and the key a MOB has here. Plotters and
/// plugins raise at <c>notifications.mob.&lt;name&gt;</c>, which has the key
/// <c>name</c>; the path the Signal K specification names,
/// <c>notifications.mob</c>, has no name and is its own key. So a key is
/// never empty. Saved records hold it: it must not change between versions.
/// </summary>
internal static class MobPath
{
    private const string Root = "notifications.";
    private const string Bare = Root + "mob";
    private const string Prefix = Bare + ".";

    /// <summary>Whether a MOB is raised at <paramref name="path"/>.</summary>
    public static bool Is(string path) =>
        path.StartsWith(Bare, StringComparison.Ordinal) && (path.Length == Bare.Length || path[Bare.Length] == '.');

    /// <summary>The key of the MOB at a path that <see cref="Is"/> one.</summary>
    public static ReadOnlySpan<char> KeySpanOf(string path) =>
        path.Length > Prefix.Length ? path.AsSpan(Prefix.Length) : path;

    /// <inheritdoc cref="KeySpanOf"/>
    public static string KeyOf(string path) => KeySpanOf(path).ToString();

    /// <summary>The path of the MOB with the key
    /// <paramref name="key"/>.</summary>
    public static string Of(string key) => key is Bare or Prefix ? key : Prefix + key;

    /// <summary>That path as the notifications API takes it, below
    /// <c>notifications</c>.</summary>
    public static string ApiPathOf(string key) => Of(key)[Root.Length..];
}
