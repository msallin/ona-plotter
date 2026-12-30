using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace OnaPlotter.Server;

/// <summary>
/// What the host writes into the published bundle from its environment
/// variables, at each start.
/// </summary>
public static class RuntimeConfig
{
    private const string BaseTag = "<base href=\"";

    /// <summary>Writes the values that are set into the files under
    /// <paramref name="webRootPath"/>. One that is not set, or blank, leaves
    /// its file as it was published.</summary>
    public static void Apply(string? serverUrl, string? baseHref, string? webRootPath, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) && string.IsNullOrWhiteSpace(baseHref)) return;

        if (!Directory.Exists(webRootPath))
        {
            // `dotnet run` serves the WASM project's files, not a wwwroot of
            // the Server's own.
            logger.LogWarning(
                "Env-driven config requested but wwwroot is not materialized at {Path}; " +
                "this is normal under `dotnet run`. The published Docker image will template " +
                "settings as expected.",
                webRootPath);
            return;
        }

        if (!string.IsNullOrWhiteSpace(serverUrl))
        {
            File.WriteAllText(Path.Combine(webRootPath, "appsettings.json"), AppSettingsJson(serverUrl));
            logger.LogInformation("Wrote SignalK:ServerUrl = {Url} to appsettings.json", serverUrl.Trim());
        }

        if (!string.IsNullOrWhiteSpace(baseHref))
        {
            PatchIndex(Path.Combine(webRootPath, "index.html"), NormalizeBaseHref(baseHref), logger);
        }
    }

    private static void PatchIndex(string indexPath, string baseHref, ILogger logger)
    {
        if (!File.Exists(indexPath))
        {
            logger.LogWarning("BASE_HREF set but there is no {Path}", indexPath);
            return;
        }

        if (PatchBaseHref(File.ReadAllText(indexPath), baseHref) is not { } patched)
        {
            logger.LogWarning("BASE_HREF set but no whole <base href=\"...\"> tag found in index.html");
            return;
        }

        File.WriteAllText(indexPath, patched);
        logger.LogInformation("Patched <base href> in index.html to {BaseHref}", baseHref);
    }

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
