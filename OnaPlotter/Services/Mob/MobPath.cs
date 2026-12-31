namespace OnaPlotter.Services.Mob;

/// <summary>
/// The notification paths of MOBs, and the key a MOB has here. Plotters and
/// plugins raise at <c>notifications.mob.&lt;name&gt;</c>, which has the key
/// <c>name</c>; the path the Signal K specification names,
/// <c>notifications.mob</c>, has no name and is its own key. So a key is
/// never empty. A name that reads as such a path itself
/// (<c>notifications.mob.notifications.mob.x</c>) could be taken for that
/// one: the whole path is the key there too.
/// <para>Plotters name each MOB's path by a UUID of its own. Any other path
/// is shared: several devices may raise there at once. Each of their MOBs is
/// kept under a path of its own, the server's with the raiser appended
/// (<see cref="ForRaiser"/>):
/// <c>notifications.mob|70a8be31-0be7-4879-acbf-ad0c3e293b6d</c>. Its key
/// has the raiser too, the name does not.</para>
/// <para>Saved records hold keys and names: they must not change between
/// versions.</para>
/// </summary>
internal static class MobPath
{
    private const string Root = "notifications.";
    private const string Bare = Root + "mob";
    private const string Prefix = Bare + ".";
    private const char RaiserMark = '|';

    /// <summary>Whether a MOB is raised at <paramref name="path"/>, the
    /// server's or one with its raiser.</summary>
    public static bool Is(ReadOnlySpan<char> path) =>
        path.StartsWith(Bare)
        && (path.Length == Bare.Length || path[Bare.Length] is '.' or RaiserMark);

    /// <summary>The key of the MOB at a path that <see cref="Is"/> one.</summary>
    public static string KeyOf(string path) => NameSpan(path).ToString();

    /// <summary>The path of the MOB with the key
    /// <paramref name="key"/>.</summary>
    public static string Of(string key) => Is(key) ? key : Prefix + key;

    /// <summary>The server's path of a MOB kept at
    /// <paramref name="path"/>.</summary>
    public static string ServerPathOf(string path) => ServerSpan(path).ToString();

    /// <summary>The key without the raiser.</summary>
    public static ReadOnlySpan<char> NameSpanOf(string path) => NameSpan(ServerSpan(path));

    /// <summary>The name in <paramref name="key"/>.</summary>
    public static string NameOf(string key) => NameSpanOf(Of(key)).ToString();

    /// <summary>Whether the MOB kept at <paramref name="path"/> was raised
    /// at <paramref name="serverPath"/>.</summary>
    public static bool IsAt(string path, string serverPath) =>
        path.StartsWith(serverPath, StringComparison.Ordinal)
        && (path.Length == serverPath.Length || path[serverPath.Length] == RaiserMark);

    /// <summary>Whether only one MOB is ever raised under
    /// <paramref name="name"/>.</summary>
    public static bool NamesOneMob(ReadOnlySpan<char> name) => Guid.TryParse(name, out _);

    /// <summary>Where the MOB <paramref name="raiser"/> raised at
    /// <paramref name="serverPath"/> is kept: the path itself when it has
    /// one MOB only, is named after the alarm, or nobody says who raised
    /// it.</summary>
    public static string ForRaiser(string serverPath, MobRaiser raiser)
    {
        var name = NameSpan(serverPath);
        return !raiser.IsKnown || NamesOneMob(name) || name.SequenceEqual(raiser.Id)
            ? serverPath
            : string.Concat(serverPath, [RaiserMark], raiser.Id ?? raiser.Source);
    }

    /// <summary>That path as the notifications API takes it, below
    /// <c>notifications</c>.</summary>
    public static string ApiPathOf(string key) => Of(key)[Root.Length..];

    private static ReadOnlySpan<char> NameSpan(ReadOnlySpan<char> path)
    {
        if (path.Length <= Prefix.Length || path[Prefix.Length] == RaiserMark || !path.StartsWith(Prefix)) return path;
        var name = path[Prefix.Length..];
        return Is(name) ? path : name;
    }

    // The first mark: a path of the server's holds none, a source may.
    private static ReadOnlySpan<char> ServerSpan(string path) =>
        path.IndexOf(RaiserMark) is >= 0 and var at ? path.AsSpan(0, at) : path;
}
