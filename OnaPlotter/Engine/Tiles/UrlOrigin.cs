namespace OnaPlotter.Engine.Tiles;

/// <summary>
/// The origin (scheme, host and port) of a tile URL template: the unit
/// <see cref="MapFrame"/> keeps a link state for, so the boat's own
/// Signal K server answering does not end the offline state of an
/// internet weather server. Resolved once per source, never per tile.
/// It reads the template as the browser's URL parser does (WHATWG) as far
/// as the origin goes, so a template JS fetches from a server never shares
/// a link state with the page's own server.
/// </summary>
/// <remarks>
/// Two spellings of one server that this does not fold get two link
/// states, each still correct for its own tiles (it only takes each
/// spelling its own failures to count as down):
/// <list type="bullet">
///   <item>A placeholder in the host (<c>{s}.tile.example.org</c>) is one
///   origin for all its subdomains, and a separate one from a template
///   that names a subdomain literally (<c>a.tile.example.org</c>).</item>
///   <item>A protocol-relative template (<c>//host</c>) and a relative one
///   take the page's scheme or origin, which the engine does not know:
///   they stay apart from <c>https://host</c>, and <c>//host:443</c> keeps
///   its port.</item>
/// </list>
/// </remarks>
public static class UrlOrigin
{
    /// <summary>
    /// The template's origin:
    /// <list type="bullet">
    ///   <item>After the browser's clean-up: leading and trailing C0
    ///   controls and spaces trimmed, tabs and line breaks removed.</item>
    ///   <item><c>scheme://host[:port]</c>, lower-cased, without user info,
    ///   without trailing dots on the host, with the port's leading zeros
    ///   dropped, and without an empty port or the scheme's default one
    ///   (80 for http and ws, 443 for https and wss, 21 for ftp). For
    ///   http, https, ws, wss, ftp and file a <c>\</c> counts as
    ///   <c>/</c>.</item>
    ///   <item><c>blob:</c> takes the origin of the http(s) URL inside it;
    ///   any other blob (a nested <c>blob:blob:</c> too) is an origin of
    ///   its own.</item>
    ///   <item><c>//host[:port]</c> for a protocol-relative template.</item>
    ///   <item>The empty string (the page's own origin) only for a template
    ///   that is relative: a path, or a first segment without a scheme
    ///   colon or a placeholder. A template that starts with a placeholder
    ///   (<c>{scheme}://host</c>, <c>{base}/tiles</c>) cannot be classified
    ///   and is an origin of its own; so is an opaque one
    ///   (<c>data:</c>).</item>
    /// </list>
    /// </summary>
    public static string Of(string urlTemplate)
    {
        ArgumentNullException.ThrowIfNull(urlTemplate);
        return OfClean(Clean(urlTemplate));
    }

    private static string OfClean(string url)
    {
        if (url.Length == 0) return "";
        int colon = SchemeEnd(url);
        if (colon > 0)
        {
            string scheme = url[..colon].ToLowerInvariant();
            string rest = url[(colon + 1)..];
            if (scheme == "blob")
            {
                // blob:blob:... nests no further: an origin of its own.
                string inner = rest.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) ? "" : OfClean(rest);
                // Any other inner URL makes the blob an origin of its own.
                return inner.StartsWith("http://", StringComparison.Ordinal) || inner.StartsWith("https://", StringComparison.Ordinal)
                    ? inner : OwnOrigin(url);
            }
            bool special = scheme is "http" or "https" or "ws" or "wss" or "ftp" or "file";
            if (special)
            {
                int start = 0;
                while (start < rest.Length && IsSlash(rest[start], special: true)) start++;
                return Authority(scheme + "://", scheme, rest, start, special: true);
            }
            if (rest.StartsWith("//", StringComparison.Ordinal)) return Authority(scheme + "://", scheme, rest, 2, special: false);
            // Opaque (data:, localhost:3000/...): an origin of its own.
            return OwnOrigin(url);
        }
        // The page is http(s), a special scheme: a leading \ is a /.
        if (url.Length >= 2 && IsSlash(url[0], special: true) && IsSlash(url[1], special: true))
            return Authority("//", "", url, 2, special: true);
        if (IsRelative(url)) return "";
        return OwnOrigin(url);
    }

    // Leading and trailing C0 controls and spaces, and every tab and line
    // break, as the browser's URL parser drops them.
    private static string Clean(string url)
    {
        int start = 0, end = url.Length;
        while (start < end && url[start] <= ' ') start++;
        while (end > start && url[end - 1] <= ' ') end--;
        var span = url.AsSpan(start, end - start);
        if (span.IndexOfAny('\t', '\n', '\r') < 0) return start == 0 && end == url.Length ? url : span.ToString();
        return string.Create(span.Length - Count(span), (start, end, url), static (dst, state) =>
        {
            int n = 0;
            foreach (char c in state.url.AsSpan(state.start, state.end - state.start))
                if (c is not ('\t' or '\n' or '\r')) dst[n++] = c;
        });
    }

    private static int Count(ReadOnlySpan<char> s)
    {
        int n = 0;
        foreach (char c in s)
            if (c is '\t' or '\n' or '\r') n++;
        return n;
    }

    // A path (/x, ./x, ?q, #f), or a first segment with neither a colon
    // (no scheme) nor a placeholder (which could stand for one).
    private static bool IsRelative(string url)
    {
        if (url[0] is '/' or '\\' or '.' or '?' or '#') return true;
        int end = url.AsSpan().IndexOfAny("/\\?#");
        var first = end < 0 ? url.AsSpan() : url.AsSpan(0, end);
        return first.IndexOfAny(':', '{') < 0;
    }

    // An unclassifiable template: up to the end of what may be its
    // authority, so its tiles share one link state of their own.
    private static string OwnOrigin(string url)
    {
        int sep = url.IndexOf("://", StringComparison.Ordinal);
        int from = sep >= 0 ? sep + 3 : 0;
        int end = url.AsSpan(from).IndexOfAny("/\\?#");
        return (end < 0 ? url : url[..(from + end)]).ToLowerInvariant();
    }

    private static string Authority(string prefix, string scheme, string rest, int start, bool special)
    {
        var tail = rest.AsSpan(start);
        int end = special ? tail.IndexOfAny("/\\?#") : tail.IndexOfAny('/', '?', '#');
        var authority = end < 0 ? tail : tail[..end];
        int at = authority.LastIndexOf('@');
        if (at >= 0) authority = authority[(at + 1)..];
        SplitHostPort(authority, out var host, out var port);
        host = host.TrimEnd('.');
        port = TrimLeadingZeros(port);
        if (port.SequenceEqual(DefaultPort(scheme))) port = default;
        string origin = port.IsEmpty ? string.Concat(prefix, host) : string.Concat(prefix, host, ":", port);
        return origin.ToLowerInvariant();
    }

    private static string DefaultPort(string scheme) => scheme switch
    {
        "http" or "ws" => "80",
        "https" or "wss" => "443",
        "ftp" => "21",
        _ => "\0",
    };

    private static bool IsSlash(char c, bool special) => c == '/' || (special && c == '\\');

    // The index of the colon after a valid scheme, else -1.
    private static int SchemeEnd(string url)
    {
        if (!char.IsAsciiLetter(url[0])) return -1;
        for (int i = 1; i < url.Length; i++)
        {
            char c = url[i];
            if (c == ':') return i;
            if (!char.IsAsciiLetterOrDigit(c) && c != '+' && c != '-' && c != '.') return -1;
        }
        return -1;
    }

    // An IPv6 literal keeps its brackets and its colons.
    private static void SplitHostPort(ReadOnlySpan<char> authority, out ReadOnlySpan<char> host, out ReadOnlySpan<char> port)
    {
        int colon = authority.LastIndexOf(':');
        int bracket = authority.LastIndexOf(']');
        if (colon < 0 || colon < bracket)
        {
            host = authority;
            port = default;
            return;
        }
        host = authority[..colon];
        port = authority[(colon + 1)..];
    }

    // ":0443" is port 443, ":000" port 0.
    private static ReadOnlySpan<char> TrimLeadingZeros(ReadOnlySpan<char> port)
    {
        var trimmed = port.TrimStart('0');
        return trimmed.IsEmpty && !port.IsEmpty ? port[^1..] : trimmed;
    }
}
