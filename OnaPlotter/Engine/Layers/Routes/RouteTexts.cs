using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Routes;

/// <summary>The words on a route's waypoints, as <c>routeLayer.js</c> and
/// <c>activeRouteLayer.js</c> (<c>waypointTooltip</c>) put them together.</summary>
internal static class RouteTexts
{
    private const string Dot = " · ";

    /// <summary>A saved route's vertex: "Harbour run [3] · Buoy A", or
    /// "WPT 3" on a route without a name.</summary>
    public static string SavedVertex(string? routeName, int index, string? label)
    {
        string text = string.IsNullOrEmpty(routeName) ? $"WPT {index + 1}" : $"{routeName} [{index + 1}]";
        return string.IsNullOrEmpty(label) ? text : text + Dot + label;
    }

    /// <summary>An active-route waypoint's tooltip: "3 · Buoy A"; its
    /// forecast is drawn after it.</summary>
    public static string Waypoint(int index, RouteWaypointLabel? label) =>
        string.IsNullOrEmpty(label?.Point) ? $"{index + 1}" : $"{index + 1}{Dot}{label.Point}";

    /// <summary>The next waypoint's label, always on the chart and so
    /// compact: "WP 3 · Buoy A · 14 kn g20", the point's text cut to
    /// <paramref name="maxPointChars"/>, the forecast left out on a
    /// <paramref name="compact"/> chart (<c>.route-wx-label</c>).</summary>
    public static string Next(int index, RouteWaypointLabel? label, int maxPointChars, bool compact)
    {
        string text = $"WP {index + 1}";
        if (label?.Point is { Length: > 0 } point) text += Dot + Cut(point, maxPointChars);
        return !compact && label?.Short is { Length: > 0 } forecast ? text + Dot + forecast : text;
    }

    /// <summary>What the next waypoint's label leaves out, for the mouse:
    /// "Buoy A · 14:20 · 14 kn g20"; empty when there is nothing.</summary>
    public static string NextTitle(RouteWaypointLabel? label)
    {
        string point = label?.Point ?? "", full = label?.Full ?? "";
        return point.Length > 0 && full.Length > 0 ? point + Dot + full : point + full;
    }

    /// <summary>The text on one line, at most <paramref name="maxChars"/>
    /// UTF-16 units with its ellipsis; never half a surrogate pair.</summary>
    public static string Cut(string text, int maxChars)
    {
        text = text.ReplaceLineEndings(" ");
        if (text.Length <= maxChars) return text;
        int keep = Math.Max(1, maxChars - 1);
        if (char.IsHighSurrogate(text[keep - 1])) keep--;
        return text.AsSpan(0, keep).TrimEnd().ToString() + "…";
    }
}
