using System.Globalization;
using System.Text;
using System.Text.Json;

namespace OnaPlotter.Utilities;

/// <summary>
/// One row of the raw stream page: a value of a Signal K delta with the update
/// it came in, or a whole message that is not such a delta.
/// <code>
/// {"context":"vessels.urn:mrn:imo:mmsi:244000001","updates":[{"$source":"n2k.7",
///  "timestamp":"2026-05-01T10:00:00Z","values":[{"path":"navigation.speedOverGround","value":3.2}]}]}
///   -> 244000001 | 7 | navigation.speedOverGround | 3.2
/// {"name":"signalk-server","version":"2.30.0"}
///   -> - | (raw) | {"name":"signalk-server","version":"2.30.0"}
/// </code>
/// The labels are made once, not at each render.
/// </summary>
internal sealed class RawDelta
{
    private const string NoPath = "(no path)";
    private const string WholeMessage = "(raw)";
    private const int MaxSummary = 60;
    private const int MaxKeys = 4;

    // The row's own value as it arrived; null for a whole message.
    private readonly string? _valueJson;
    private string? _prettyJson;

    private RawDelta(string json, DateTime utc, string context, string source, string path, string valueSummary, string? valueJson)
    {
        Json = json;
        TimeLabel = utc.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        Context = context;
        ContextLabel = context switch { "" => "-", "vessels.self" => "self", _ => LastPart(context, ':') };
        Source = source;
        SourceLabel = LastPart(source, '.');
        Path = path;
        ValueSummary = valueSummary;
        _valueJson = valueJson;
    }

    /// <summary>The whole message, which the search looks through.</summary>
    public string Json { get; }

    /// <summary>When the update was observed, or when the message came if it
    /// does not tell; local time.</summary>
    public string TimeLabel { get; }

    public string Context { get; }

    /// <summary>"self", or the last part of a vessel's name:
    /// "urn:mrn:imo:mmsi:123456789" -> "123456789".</summary>
    public string ContextLabel { get; }

    public string Source { get; }

    /// <summary>The device without its connection: "n2k-gateway.7" ->
    /// "7".</summary>
    public string SourceLabel { get; }

    public string Path { get; }

    /// <summary>The value in one line: a number, a text cut short, the first
    /// keys of an object.</summary>
    public string ValueSummary { get; }

    /// <summary>The text of the opened row, formatted when it is first opened:
    /// most rows never are.</summary>
    public string PrettyJson => _prettyJson ??= _valueJson is null ? Json : PrettyPrint(_valueJson);

    /// <summary>The rows of a message: one for each value, and one for the
    /// whole of a message, or an update, without any.</summary>
    /// <param name="json">The message as it came.</param>
    /// <param name="nowUtc">When it came.</param>
    public static IReadOnlyList<RawDelta> Parse(string json, DateTime nowUtc)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return [Whole("", nowUtc)];
            string context = TextOf(root, "context");
            if (!root.TryGetProperty("updates", out var updates) || updates.ValueKind != JsonValueKind.Array)
                return [Whole(context, nowUtc)];

            var rows = new List<RawDelta>();
            foreach (var update in updates.EnumerateArray())
            {
                var utc = SignalkTimestamp.TryParseUtc(TextOf(update, "timestamp"), out var told) ? told : nowUtc;
                string source = SourceOf(update);
                if (!update.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array)
                {
                    rows.Add(Whole(context, utc, source));
                    continue;
                }
                foreach (var value in values.EnumerateArray())
                {
                    rows.Add(new RawDelta(json, utc, context, source,
                        TextOf(value, "path") is { Length: > 0 } path ? path : NoPath,
                        value.TryGetProperty("value", out var v) ? Summarise(v) : "",
                        value.GetRawText()));
                }
            }
            return rows;
        }
        // Broken JSON; or a member of another kind than Signal K has there, or
        // a text cut within an emoji, neither of which can be read.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return [Whole("", nowUtc)];
        }

        RawDelta Whole(string context, DateTime utc, string source = "") =>
            new(json, utc, context, source, WholeMessage, Shortened(json), null);
    }

    /// <summary>Whether a message can hold a value on a subscribed path. Looks
    /// at the text only: cheap enough for every message.
    /// <code>
    /// "radars.*.controls.power" in {... "path":"radars.nav1.controls.power" ...} -> true
    /// </code></summary>
    public static bool Mentions(string json, string path)
    {
        int from = 0;
        foreach (var part in path.AsSpan().Split('*'))
        {
            var text = path.AsSpan()[part];
            int at = json.AsSpan(from).IndexOf(text, StringComparison.Ordinal);
            if (at < 0) return false;
            from += at + text.Length;
        }
        return true;
    }

    private static string TextOf(JsonElement parent, string member) =>
        parent.TryGetProperty(member, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    // Two sensors on one path come as two updates: their sources tell them
    // apart. Older servers have an object with a label, or a text, instead of
    // $source.
    private static string SourceOf(JsonElement update)
    {
        if (TextOf(update, "$source") is { Length: > 0 } reference) return reference;
        return update.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object
            ? TextOf(source, "label")
            : TextOf(update, "source");
    }

    // "a.b.c" -> "c"; a name without a last part stays whole.
    private static string LastPart(string name, char separator)
    {
        string last = name[(name.LastIndexOf(separator) + 1)..];
        return last.Length > 0 ? last : name;
    }

    private static string Summarise(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => v.TryGetDouble(out double d) ? d.ToString("G6", CultureInfo.InvariantCulture) : v.GetRawText(),
        JsonValueKind.String => $"\"{Shortened(v.GetString()!)}\"",
        JsonValueKind.Array => $"[{v.GetArrayLength()} items]",
        JsonValueKind.Object => $"{{{string.Join(", ", v.EnumerateObject().Take(MaxKeys).Select(p => p.Name))}{(v.GetPropertyCount() > MaxKeys ? ", …" : "")}}}",
        _ => v.GetRawText(),
    };

    private static string Shortened(string text) =>
        text.Length <= MaxSummary ? text : text[..(MaxSummary - 1)] + "…";

    private static string PrettyPrint(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                doc.RootElement.WriteTo(writer);
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        // Half an emoji parses but cannot be written again.
        catch (InvalidOperationException) { return json; }
    }
}
