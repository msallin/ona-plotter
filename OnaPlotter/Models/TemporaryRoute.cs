using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Models;

/// <summary>
/// The mark of a temporary route: a copy this app made of a route to end it
/// early (<see cref="Services.Routes.TemporaryRouteCopy"/>), stored only as long
/// as it is followed. It is in the route's <c>feature.properties</c>:
/// <code>
/// "onaPlotter": { "copyOf": "Day sail", "copyOfId": "6b1f…", "content": "9F86D081884C7D65" }
/// </code>
/// <para><c>content</c> stands for everything else the route has. A route that
/// somebody renamed, edited or added anything to, in this app or another, has
/// the mark and other content: it is theirs then, an ordinary route, and never
/// deleted unasked.</para>
/// <para>Freeboard has temporary routes too, marked with <c>temporary</c>. A
/// copy must not carry that mark: Freeboard keeps only the newest route that
/// has it, and would delete the one its user drew. Nor is a route that has it
/// one of this app's.</para>
/// </summary>
public static class TemporaryRoute
{
    /// <summary>The property the mark is in.</summary>
    public const string Mark = "onaPlotter";

    /// <summary>Freeboard's mark.</summary>
    public const string FreeboardMark = "temporary";

    private const string CopyOf = "copyOf";
    private const string CopyOfId = "copyOfId";
    private const string Content = "content";
    private const string LegStart = "legStart";

    /// <summary>Whether it is a copy of this app's, as it was made.</summary>
    internal static bool Is(SignalkRoute route) =>
        route.Stored is { } stored && TextOf(route, Content) is { } content && content == ContentOf(stored);

    /// <summary>Whether it is this copy, as it was sent.</summary>
    /// <param name="route">A route.</param>
    /// <param name="body">The copy (<see cref="Set"/>).</param>
    internal static bool IsSame(SignalkRoute route, JsonObject body) =>
        route.IsTemporary && TextOf(route, Content) == (string?)body["feature"]?["properties"]?[Mark]?[Content];

    /// <summary>Whether <paramref name="route"/> is the route that was followed
    /// before, but for its end: a copy of it, or both of the same one. Their
    /// waypoints have the same numbers.</summary>
    /// <param name="route">The route followed now.</param>
    /// <param name="beforeId">Id of the route followed before.</param>
    /// <param name="before">That route; null when it is not known.</param>
    internal static bool GoesOnFrom(SignalkRoute? route, string beforeId, SignalkRoute? before) =>
        route is { IsTemporary: true } && SourceIdOf(route) is { } source
        && (source == beforeId || before is { IsTemporary: true } && SourceIdOf(before) == source);

    /// <summary>The name of the route it was copied from; null for a route
    /// without the mark.</summary>
    internal static string? SourceNameOf(SignalkRoute route) => TextOf(route, CopyOf);

    /// <summary>The id of that route.</summary>
    internal static string? SourceIdOf(SignalkRoute route) => TextOf(route, CopyOfId);

    private static string? TextOf(SignalkRoute route, string key) =>
        route.Feature?.Properties?.OnaPlotter is { ValueKind: JsonValueKind.Object } mark
            && mark.TryGetProperty(key, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;

    /// <summary>Marks a route, which is complete but for that.</summary>
    /// <param name="body">The resource as it is to be written.</param>
    /// <param name="sourceName">The name of the route it is a copy of.</param>
    /// <param name="sourceId">Its id.</param>
    internal static void Set(JsonObject body, string sourceName, string sourceId) => body["feature"]!["properties"]![Mark] = new JsonObject
    {
        [CopyOf] = sourceName,
        [CopyOfId] = sourceId,
        [Content] = ContentOf(JsonSerializer.SerializeToElement(body, SignalkJsonContext.Default.JsonObject)),
    };

    /// <summary>Makes the route an ordinary one, also for Freeboard, which
    /// deletes the ones that have its mark: what the helm has worked on is not
    /// to vanish.</summary>
    /// <param name="body">The resource as it is written.</param>
    internal static void Remove(JsonObject body)
    {
        if (body["feature"]?["properties"] is not JsonObject properties) return;
        properties.Remove(Mark);
        properties.Remove(FreeboardMark);
    }

    /// <summary>The entry of the point where the leg began that the boat was on
    /// when the copy was made. It is a place on the water, no waypoint of the
    /// route: nobody means to go back there. The point has a mark of its own,
    /// so that it is known also in a copy of the copy and after a
    /// rename.</summary>
    internal static JsonObject LegStartEntry() => new()
    {
        ["name"] = "Rejoin",
        [Mark] = new JsonObject { [LegStart] = true },
    };

    /// <summary>The last point of the route that is where a leg began
    /// (<see cref="LegStartEntry"/>), as 0-based index in the direction of travel;
    /// null without one.</summary>
    /// <param name="route">The route.</param>
    /// <param name="reverse">It is followed from its end.</param>
    internal static int? LegStartIndex(SignalkRoute route, bool reverse)
    {
        if (route.Feature?.Properties?.CoordinatesMeta is not { ValueKind: JsonValueKind.Array } entries) return null;
        int count = entries.GetArrayLength();
        for (int i = count - 1; i >= 0; i--)
            if (IsLegStart(route, reverse ? count - 1 - i : i)) return i;
        return null;
    }

    /// <summary>Whether a point of the route is where a leg began.</summary>
    /// <param name="route">The route.</param>
    /// <param name="index">0-based index in the stored order.</param>
    internal static bool IsLegStart(SignalkRoute route, int index) =>
        route.Feature?.Properties?.CoordinatesMeta is { ValueKind: JsonValueKind.Array } entries
        && index < entries.GetArrayLength()
        && entries[index] is { ValueKind: JsonValueKind.Object } entry
        && entry.TryGetProperty(Mark, out var mark) && mark.ValueKind == JsonValueKind.Object
        && mark.TryGetProperty(LegStart, out var isStart) && isStart.ValueKind == JsonValueKind.True;

    // By value: neither the order of the fields nor the spelling of a number
    // counts, as a server or a client may write it anew. Null when it cannot be
    // read, which no route of this app's is.
    private static string? ContentOf(JsonElement route)
    {
        var text = new StringBuilder();
        try { Write(route, "", text); }
        catch (InvalidOperationException) { return null; }   // text that is no valid Unicode
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 8);
    }

    private static void Write(JsonElement value, string path, StringBuilder text)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                text.Append('{');
                foreach (var field in value.EnumerateObject().OrderBy(f => f.Name, StringComparer.Ordinal))
                {
                    if (path.Length == 0 && ResourceBodyMerge.IsServerStamp(field.Name)
                        || path == "/feature/properties" && field.Name == Mark) continue;
                    text.Append(JsonEncodedText.Encode(field.Name)).Append(':');
                    Write(field.Value, $"{path}/{field.Name}", text);
                    text.Append(',');
                }
                text.Append('}');
                break;
            case JsonValueKind.Array:
                text.Append('[');
                foreach (var item in value.EnumerateArray())
                {
                    Write(item, path + "/", text);
                    text.Append(',');
                }
                text.Append(']');
                break;
            case JsonValueKind.Number:
                text.Append(value.TryGetDouble(out double number) ? number.ToString("R", CultureInfo.InvariantCulture) : value.GetRawText());
                break;
            case JsonValueKind.String:
                text.Append('"').Append(JsonEncodedText.Encode(value.GetString()!)).Append('"');
                break;
            default:
                text.Append(value.ValueKind);
                break;
        }
    }
}
