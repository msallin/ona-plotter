using System.Text.Json;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary><see cref="ICrowsNestNotesApi"/> over <see cref="ResourceHttp"/>. Bodies
/// are parsed by hand: one bad entry must not cost the others. The plugin's
/// HTML (<c>description</c>) is never read.</summary>
public sealed class CrowsNestNotesApi : ICrowsNestNotesApi
{
    internal const int MaxPoints = 5000;

    // Against a broken answer.
    internal const int MaxSections = 50;
    internal const int MaxItems = 100;
    internal const int MaxText = 4000;

    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly ILogger<CrowsNestNotesApi> _logger;

    public CrowsNestNotesApi(HttpClient http, ISignalKBaseUrl baseUrl, ILogger<CrowsNestNotesApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _logger = logger;
    }

    public async Task<ApiResult<bool>> IsPresentAsync(CancellationToken ct = default)
    {
        var result = await ResourceHttp.GetJsonAsync(_http, _baseUrl.Combine(SignalKUrls.NotesProvidersPath),
            _logger, static root => ParseProviders(root), ct);
        return result.StatusCode == 404 ? ApiResult<bool>.Ok(false) : result;
    }

    public Task<ApiResult<CrowsNestAnswer>> GetPointsAsync(GeoBounds box, CancellationToken ct = default) =>
        ResourceHttp.GetJsonAsync(_http, _baseUrl.Combine(SignalKUrls.CrowsNestPoints(box)), _logger,
            static root => ParsePoints(root), ct);

    public Task<ApiResult<CrowsNestDetail>> GetDetailAsync(string id, CancellationToken ct = default) =>
        ResourceHttp.GetJsonAsync(_http, _baseUrl.Combine(SignalKUrls.CrowsNestPoint(id)), _logger,
            static root => ParseDetail(root), ct);

    private static bool ParseProviders(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) throw new JsonException("note providers are no list");
        foreach (var id in root.EnumerateArray())
            if (id.IsText(SignalKUrls.CrowsNestPluginId)) return true;
        return false;
    }

    /// <summary>
    /// <code>
    /// {"activecaptain-10377": {"name": "Newport Yacht Club", "position": {"latitude": 41.49, "longitude": -71.32},
    ///   "url": "https://...", "properties": {"source": "activecaptain", "sources": ["activecaptain", "openseamap"],
    ///   "attribution": "...", "plugin": "signalk-crows-nest", "crowsNest": {"type": "Marina"}}}}
    /// </code>
    /// </summary>
    internal static CrowsNestAnswer ParsePoints(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("points are no map");
        var points = new List<CrowsNestPoint>();
        var answered = new HashSet<string>(StringComparer.Ordinal);
        // Sources and credits repeat across nearly all entries: one string each.
        var shared = new List<string>();
        var sources = new List<string>();
        bool isCut = false;
        int others = 0;
        foreach (var field in root.EnumerateObject())
        {
            var entry = field.Value;
            if (!entry.TryGetField("properties", out var properties)
                || !properties.TryGetField("plugin", out var plugin) || !plugin.IsText(SignalKUrls.CrowsNestPluginId))
                continue;
            ReadSources(properties, shared, sources);
            foreach (var source in sources) answered.Add(source);

            // The type first: most of a busy answer is Navigational, which is dropped.
            if (!properties.TryGetField("crowsNest", out var own) || !own.TryGetField("type", out var type)
                || type.ValueKind != JsonValueKind.String || type.IsText("Navigational")) continue;
            if (!entry.TryGetField("position", out var position)
                || position.NumberOf("latitude") is not { } lat || position.NumberOf("longitude") is not { } lon
                || !ChartPosition.IsOnGlobe(lat, lon) || field.NameOrNull() is not { } id) continue;
            var kind = TypeOf(type.TextOrNull());
            // A hazard is never cut.
            if (kind != CrowsNestType.Hazard && ++others > MaxPoints)
            {
                isCut = true;
                continue;
            }
            string? name = entry.TextOf("name")?.Trim();
            points.Add(new CrowsNestPoint(id, kind, lat, lon,
                string.IsNullOrEmpty(name) || name.StartsWith("Unnamed ", StringComparison.Ordinal) ? null : name,
                sources.Count == 1 ? sources[0] : Shared(shared, string.Join(',', sources)),
                properties.TryGetField("attribution", out var credit) ? Shared(shared, credit) : null,
                HttpAddress.OrNull(entry.TextOf("url"))));
        }
        return new CrowsNestAnswer(points, answered, isCut);
    }

    // "sources" is absent when there is only one, then "source" is it.
    private static void ReadSources(JsonElement properties, List<string> shared, List<string> into)
    {
        into.Clear();
        if (properties.TryGetField("sources", out var all) && all.ValueKind == JsonValueKind.Array)
        {
            foreach (var one in all.EnumerateArray())
                if (Shared(shared, one) is { } name) into.Add(name);
        }
        if (into.Count == 0 && properties.TryGetField("source", out var source) && Shared(shared, source) is { } only)
            into.Add(only);
    }

    private static string? Shared(List<string> known, JsonElement text)
    {
        foreach (var one in known)
            if (text.IsText(one)) return one;
        return text.TextOrNull() is { } fresh ? Shared(known, fresh) : null;
    }

    private static string Shared(List<string> known, string text)
    {
        foreach (var one in known)
            if (one == text) return one;
        if (known.Count < 32) known.Add(text);
        return text;
    }

    // The default arm is right here: it is outside data, and a new type of a
    // later plugin must show up.
    private static CrowsNestType TypeOf(string? type) => type switch
    {
        "Marina" => CrowsNestType.Marina,
        "BoatRamp" => CrowsNestType.BoatRamp,
        "Anchorage" => CrowsNestType.Anchorage,
        "Hazard" => CrowsNestType.Hazard,
        "Business" => CrowsNestType.Business,
        "Bridge" => CrowsNestType.Bridge,
        "Lock" => CrowsNestType.Lock,
        "Dam" => CrowsNestType.Dam,
        "Ferry" => CrowsNestType.Ferry,
        "Inlet" => CrowsNestType.Inlet,
        "LocalKnowledge" => CrowsNestType.LocalKnowledge,
        "Airport" => CrowsNestType.Airport,
        _ => CrowsNestType.Other,
    };

    /// <summary>
    /// <code>
    /// {"properties": {"crowsNest": {"schemaVersion": 1, "sections": [{"id": "dockage", "title": "Dockage",
    ///   "items": [{"label": "Maximum LOA", "value": 150, "kind": "measure", "unit": "Foot"}]}]}}}
    /// </code>
    /// </summary>
    internal static CrowsNestDetail ParseDetail(JsonElement root)
    {
        if (!root.TryGetField("properties", out var properties) || !properties.TryGetField("crowsNest", out var own)
            || own.ValueKind != JsonValueKind.Object) throw new JsonException("no details of a point");
        if (own.NumberOf("schemaVersion") != 1) return new CrowsNestDetail([], IsNewer: true);

        var sections = new List<CrowsNestDetailSection>();
        if (own.TryGetField("sections", out var all) && all.ValueKind == JsonValueKind.Array)
        {
            foreach (var section in all.EnumerateArray())
            {
                if (sections.Count == MaxSections) break;
                if (!section.TryGetField("items", out var list) || list.ValueKind != JsonValueKind.Array) continue;
                var items = new List<CrowsNestItem>();
                foreach (var item in list.EnumerateArray())
                {
                    if (items.Count == MaxItems) break;
                    if (ParseItem(item) is { } read) items.Add(read);
                }
                if (items.Count > 0)
                    sections.Add(new CrowsNestDetailSection(
                        Cut(section.TextOf("id")) ?? "", Cut(section.TextOf("title")) ?? "", items));
            }
        }
        return new CrowsNestDetail(sections, IsNewer: false);
    }

    private static CrowsNestItem? ParseItem(JsonElement item)
    {
        if (Cut(item.TextOf("label")) is not { Length: > 0 } label || !item.TryGetField("value", out var value))
            return null;
        string? text = value.TextOrNull() is { } read && !string.IsNullOrWhiteSpace(read) ? Cut(read) : null;
        double? number = item.NumberOf("value");
        bool? flag = value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
        if (text is null && number is null && flag is null) return null;
        var kind = item.TextOf("kind") switch
        {
            "measure" => CrowsNestItemKind.Measure,
            "count" => CrowsNestItemKind.Count,
            "availability" => CrowsNestItemKind.Availability,
            "flag" => CrowsNestItemKind.Flag,
            "rating" => CrowsNestItemKind.Rating,
            "link" => CrowsNestItemKind.Link,
            "note" => CrowsNestItemKind.Note,
            _ => CrowsNestItemKind.Text,
        };
        return new CrowsNestItem(label, kind, text, number, flag, Cut(item.TextOf("unit")));
    }

    private static string? Cut(string? text) => text is { Length: > MaxText } ? text[..MaxText] : text;
}
