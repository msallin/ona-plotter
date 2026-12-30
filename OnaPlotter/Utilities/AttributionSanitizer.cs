using System.Net;

namespace OnaPlotter.Utilities;

/// <summary>
/// A chart's attribution ends up as <c>innerHTML</c> in the chart's credit
/// line, and a chart server is a trust boundary: a hostile one would else run
/// script in the app's origin. So what comes over the network is escaped; only
/// the app's own credits (<see cref="BuiltInCharts"/>), with their licence
/// links, pass as HTML.
/// </summary>
public static class AttributionSanitizer
{
    /// <summary>The text to hand to the credit line, empty for
    /// none.</summary>
    public static string Sanitize(string? raw, bool trusted)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        if (trusted) return raw;
        // All of it, links too: keeping some tags would take an HTML parser
        // to ship and to trust.
        return WebUtility.HtmlEncode(raw);
    }
}
