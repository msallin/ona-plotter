namespace OnaPlotter.Services.Mob;

/// <summary>
/// The notification paths of MOBs, and the key a MOB has here: the tail of
/// its path (<c>notifications.mob.abc</c> has the key <c>abc</c>). Saved
/// records hold the key, so it must not change between versions.
/// </summary>
internal static class MobPath
{
    private const string Root = "notifications.";
    private const string Prefix = Root + "mob.";

    /// <summary>Whether a MOB is raised at <paramref name="path"/>.</summary>
    public static bool Is(string path) => path.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>The key of the MOB at a path that <see cref="Is"/> one.</summary>
    public static ReadOnlySpan<char> KeySpanOf(string path) => path.AsSpan(Prefix.Length);

    /// <inheritdoc cref="KeySpanOf"/>
    public static string KeyOf(string path) => KeySpanOf(path).ToString();

    /// <summary>The path of the MOB with the key
    /// <paramref name="key"/>.</summary>
    public static string Of(string key) => Prefix + key;

    /// <summary>That path as the notifications API takes it, below
    /// <c>notifications</c>.</summary>
    public static string ApiPathOf(string key) => Of(key)[Root.Length..];
}
