using System.Net;
using System.Text.Json;

namespace OnaPlotter.Server;

/// <summary>
/// What the host writes into the published bundle from its environment
/// variables. Text in, text out; <c>Program.cs</c> does the file work.
/// </summary>
public static class RuntimeConfig
{
    private const string BaseTag = "<base href=\"";

    /// <summary><c>appsettings.json</c> naming the server, in the shape
    /// <c>SignalKBaseUrl</c> reads.</summary>
    // Written by hand: a serializer for one string would need a context of
    // its own under NativeAOT.
    public static string AppSettingsJson(string serverUrl) =>
        $"{{ \"SignalK\": {{ \"ServerUrl\": \"{JsonEncodedText.Encode(serverUrl.Trim())}\" }} }}\n";

    /// <summary>A slash in front, or the base is relative; one at the end, or
    /// the browser resolves the app's files beside the path instead of under
    /// it.</summary>
    public static string NormalizeBaseHref(string value)
    {
        var href = value.Trim();
        if (!href.StartsWith('/')) href = "/" + href;
        if (!href.EndsWith('/')) href += "/";
        return href;
    }

    /// <summary><paramref name="html"/> with <paramref name="href"/> in its
    /// base tag, or null when it has no whole one.</summary>
    public static string? PatchBaseHref(string html, string href)
    {
        var tag = html.IndexOf(BaseTag, StringComparison.Ordinal);
        if (tag < 0) return null;
        var start = tag + BaseTag.Length;
        var end = html.IndexOf('"', start);
        if (end < 0) return null;
        return string.Concat(html.AsSpan(0, start), WebUtility.HtmlEncode(href), html.AsSpan(end));
    }
}
