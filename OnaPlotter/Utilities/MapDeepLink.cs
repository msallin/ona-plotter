namespace OnaPlotter.Utilities;

/// <summary>A kind of resource a link to the chart can open.</summary>
public enum ResourceKind { Route, Waypoint, Note, Region }

public static class ResourceKinds
{
    /// <summary>What a kind is called: in a link, and in the list the server
    /// and the resource store keep it in.</summary>
    public static (string Word, string ListName) Names(this ResourceKind kind) => kind switch
    {
        ResourceKind.Route => ("route", "routes"),
        ResourceKind.Waypoint => ("waypoint", "waypoints"),
        ResourceKind.Note => ("note", "notes"),
        ResourceKind.Region => ("region", "regions"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}

/// <summary>
/// Builds and parses the deep-link query string the Resources page (and external
/// callers) attach to <c>/map?focus=...</c> or <c>/map?edit=...</c>.
/// Pure helper so the parser is testable without the Razor page; the
/// page handles dispatch: edit opens the editor of a route or region; a
/// waypoint or note is shown.
///
/// <para>Value format: <c>&lt;kind&gt;:&lt;id&gt;</c>, the kind by the word of
/// <see cref="ResourceKinds.Names"/>.</para>
///
/// <para>Examples:</para>
/// <list type="bullet">
/// <item><description><c>?focus=route:abc123</c> -> <c>(Route, abc123, false)</c></description></item>
/// <item><description><c>?edit=region:xyz</c> -> <c>(Region, xyz, true)</c></description></item>
/// <item><description><c>?garbage</c> -> null</description></item>
/// <item><description><c>?focus=route</c> (missing colon) -> null</description></item>
/// </list>
/// </summary>
public static class MapDeepLink
{
    /// <summary>Parsed deep-link target. <see cref="IsEdit"/> = true
    /// when the helm asked for the editor (came from <c>?edit=...</c>);
    /// false when the helm asked to focus + pan (<c>?focus=...</c>).</summary>
    public readonly record struct Target(ResourceKind Kind, string Id, bool IsEdit);

    /// <summary>
    /// The link that opens the chart on a resource. Relative: it resolves
    /// against the page's base, so the webapp's mount point
    /// ("/signalk-onaplotter/") is preserved.
    /// <code>
    /// (Route, "abc 1", edit: false)  -> "map?focus=route%3Aabc%201"
    /// </code>
    /// </summary>
    public static string Href(ResourceKind kind, string id, bool edit)
        => $"map?{(edit ? "edit" : "focus")}={Uri.EscapeDataString($"{kind.Names().Word}:{id}")}";

    /// <summary>Whether the query asks for the welcome card again
    /// (<c>?welcome=1</c>, once and with that value).</summary>
    public static bool AsksForWelcome(string? query) =>
        Pairs(query).Where(p => p.Key == "welcome").Select(p => p.Value).ToList() is ["1"];

    /// <summary>Parses the query portion of a URI (with or without the
    /// leading '?'). Returns null when no deep-link is present, when the
    /// value can't be split into <c>kind:id</c>, or for an unknown kind.
    /// <c>edit</c> wins over <c>focus</c> if both are present so an editor
    /// link dominates a focus link in the same request.</summary>
    public static Target? Parse(string? query)
    {
        string? raw = null;
        bool isEdit = false;
        // Single-pass scan: any 'edit=' wins immediately; 'focus='
        // is captured but loses to a later 'edit='. Avoids a second
        // pass over the segments to enforce precedence.
        foreach (var (key, value) in Pairs(query))
        {
            if (key == "edit") { raw = value; isEdit = true; break; }
            // No break here: a later edit= must still win, even when
            // focus= appears earlier in the query string.
            if (key == "focus") { raw = value; isEdit = false; }
        }
        if (raw is null) return null;

        var parts = raw.Split(':', 2);
        if (parts.Length != 2 || parts[1].Length == 0) return null;
        foreach (var kind in Enum.GetValues<ResourceKind>())
        {
            if (kind.Names().Word == parts[0]) return new Target(kind, parts[1], isEdit);
        }
        return null;
    }

    // The key=value pairs of a query, the values unescaped. Uri.Query keeps its
    // '?'; a part without a key or a '=' is none.
    private static IEnumerable<(string Key, string Value)> Pairs(string? query)
    {
        foreach (var part in (query ?? "").TrimStart('?').Split('&'))
        {
            int eq = part.IndexOf('=');
            if (eq > 0) yield return (part[..eq], Uri.UnescapeDataString(part[(eq + 1)..]));
        }
    }
}
