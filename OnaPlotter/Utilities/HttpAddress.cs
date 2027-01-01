namespace OnaPlotter.Utilities;

/// <summary>What of a third party's text may become a link.</summary>
public static class HttpAddress
{
    /// <summary>The address, trimmed, when it is an http(s) one; else null, so a
    /// "javascript:" value never becomes a link.</summary>
    public static string? OrNull(string? raw)
    {
        string? url = raw?.Trim();
        return url is not null
            && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                ? url
                : null;
    }
}
