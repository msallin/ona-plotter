using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>
/// Builds the PUT body of an in-place resource edit. Signal K's resources
/// API replaces the whole resource on PUT, so a body holding only what
/// OnaPlotter edits deletes everything else the resource carries: another
/// client's fields, spec fields OnaPlotter does not model, and its own
/// fields the edit does not touch. The resource's stored JSON
/// (<see cref="IStoredResource.Stored"/>, verbatim) is the base and the
/// edit is laid over it:
/// <code>
/// stored: { "name": "A", "type": "PoI", "feature": { "properties": { "skIcon": "anchor", "description": "old" } } }
/// edit:   { "name": "B", "feature": { "properties": { "description": "new" } } }
/// PUT:    { "name": "B", "type": "PoI", "feature": { "properties": { "skIcon": "anchor", "description": "new" } } }
/// </code>
/// Rules: a value in the edit replaces the stored one; a field the edit
/// leaves out, or sets to null, is kept (a removal is the caller's
/// explicit <see cref="JsonObject.Remove(string)"/> on the result). Objects
/// are merged key by key only at the envelope levels, <c>feature</c> and
/// <c>feature.properties</c>; any other value (geometry, position,
/// coordinatesMeta) is replaced whole, since keeping parts of an edited
/// shape (an old bbox) would contradict the new one; for the same reason
/// a new geometry drops the feature's own <c>bbox</c>. The server's
/// <c>timestamp</c> / <c>$source</c> stamps are never written back.
/// <para>A model the app built itself has no stored JSON; its typed view
/// is the base then, which holds everything it has.</para>
/// </summary>
internal static class ResourceBodyMerge
{
    // The typed view of a model without stored JSON: no nulls for fields
    // it lacks. Property names come from the models' [JsonPropertyName]s.
    private static readonly JsonSerializerOptions s_typedOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // The edit bodies (anonymous objects, as GeoJsonBuilder builds them)
    // with the web defaults HttpClient's JSON extensions write, minus the
    // nulls: an absent value keeps the stored one.
    private static readonly JsonSerializerOptions s_editOptions = new(JsonSerializerOptions.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // Top-level keys the server stamps on every resource it serves
    // (resources-fs: the file's mtime and the provider's id), not part of
    // the resource itself.
    private static readonly string[] s_serverStamps = ["timestamp", "$source"];

    /// <summary>True for a server stamp (see above): never written back,
    /// and no change to the resource.</summary>
    public static bool IsServerStamp(string key) => Array.IndexOf(s_serverStamps, key) >= 0;

    /// <summary><paramref name="edit"/> (an anonymous body, or a
    /// <see cref="JsonObject"/>) laid over the stored resource
    /// <paramref name="stored"/> (see the class summary).</summary>
    public static JsonObject Merge(IStoredResource stored, object edit)
    {
        var body = stored.Stored is { ValueKind: JsonValueKind.Object } json
            ? JsonObject.Create(json)!
            : JsonSerializer.SerializeToNode(stored, stored.GetType(), s_typedOptions) as JsonObject ?? [];
        foreach (var key in s_serverStamps) body.Remove(key);
        var over = edit as JsonObject ?? JsonSerializer.SerializeToNode(edit, edit.GetType(), s_editOptions) as JsonObject;
        if (over is not null) Overlay(body, over, EnvelopeLevel.Resource);
        return body;
    }

    private enum EnvelopeLevel { Resource, Feature, Properties }

    private static void Overlay(JsonObject target, JsonObject edit, EnvelopeLevel level)
    {
        // Detach the edit's nodes first: a node has one parent, so it can
        // only move into the target once the edit lets it go.
        var entries = edit.ToArray();
        edit.Clear();
        foreach (var (key, value) in entries)
        {
            if (value is null) continue;
            UseCanonicalKey(target, key);
            var inner = (level, key) switch
            {
                (EnvelopeLevel.Resource, "feature") => EnvelopeLevel.Feature,
                (EnvelopeLevel.Feature, "properties") => EnvelopeLevel.Properties,
                _ => (EnvelopeLevel?)null,
            };
            if (inner is { } next && value is JsonObject editInner && target[key] is JsonObject storedInner)
                Overlay(storedInner, editInner, next);
            else
                target[key] = value;
            // A feature's bbox bounds its geometry: new geometry, stale box.
            if (level == EnvelopeLevel.Feature && key == "geometry") target.Remove("bbox");
        }
    }

    // The models read case-insensitively, so a stored "Feature" or "Name"
    // is the field the edit writes as "feature" / "name". Fold every
    // spelling into the edit's one, keeping the stored value when only a
    // variant exists (a "Feature" keeps its geometry under "feature"), so
    // the PUT never carries the same field twice.
    // { "Name": "A", "Feature": { ... } } + edit key "feature" -> { "Name": "A", "feature": { ... } }
    private static void UseCanonicalKey(JsonObject target, string key)
    {
        List<string>? variants = null;
        foreach (var (k, _) in target)
        {
            if (k != key && string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                (variants ??= []).Add(k);
        }
        if (variants is null) return;
        foreach (var variant in variants)
        {
            target.TryGetPropertyValue(variant, out var node);
            target.Remove(variant);
            if (!target.ContainsKey(key)) target[key] = node;
        }
    }
}
