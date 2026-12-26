using System.Runtime.InteropServices;
using System.Text.Json;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Resources;

/// <summary>
/// Content-equality helpers for the four <c>SignalK</c> resource DTOs
/// (route, waypoint, note, region). Used by <see cref="ResourceTypeCache{T}"/>
/// to suppress <c>Changed</c> events when an upserted entry has the same
/// content as the cached one.
///
/// <para><b>Why this exists:</b> on a WS reconnect-edge reconcile,
/// <see cref="ResourceTypeCache{T}.Replace"/> walks every entry the
/// server returned and fires <c>Changed</c> for each, regardless of
/// whether the content actually differs from the cached copy. On a
/// fleet-cruising boat with 90+ resources per type that produced 90+
/// fire-and-forget tasks racing through the same JS-interop bridge,
/// blowing the WASM 5 MB stack with "memory access out of bounds".
/// Source-side dedup collapses that to "fire only for entries that
/// genuinely changed during the disconnect window" - normally zero on
/// a stable cruise.</para>
///
/// <para><b>Comparison strategy:</b> field by field, and
/// <see cref="JsonContentEquals"/> for what the models keep as JSON. The
/// GeoJSON feature is read from the resource as the server sent it, so
/// where both have that JSON it covers the feature too, and the
/// coordinates are compared once.</para>
///
/// <para><b>Future-proofing:</b> when a new field is added to any of
/// these DTOs, add a clause here too. A missing clause means the
/// dedup falsely reports "unchanged" and the UI silently ignores the
/// new field's update on the reconnect-replay path. The delta path
/// (<see cref="ResourceTypeCache{T}.Apply"/>) hits the same dedup, so
/// a missing clause also masks delta updates - same risk.</para>
/// </summary>
internal static class ResourceContentEquality
{
    public static bool RouteEquals(SignalkRoute a, SignalkRoute b)
    {
        if (ReferenceEquals(a, b)) return true;
        return a.Id == b.Id
            && a.Name == b.Name
            && a.Description == b.Description
            && a.Distance == b.Distance
            && FeatureAndStoredEqual(a.Feature, a.Stored, b.Feature, b.Stored);
    }

    public static bool WaypointEquals(SignalkWaypoint a, SignalkWaypoint b)
    {
        if (ReferenceEquals(a, b)) return true;
        return a.Id == b.Id
            && a.Name == b.Name
            && a.Description == b.Description
            && a.Latitude == b.Latitude
            && a.Longitude == b.Longitude
            && a.CreatedAt == b.CreatedAt
            && a.IsMob == b.IsMob
            && a.IsMobActive == b.IsMobActive
            && a.MobAlarmId == b.MobAlarmId
            && FeatureAndStoredEqual(a.Feature, a.Stored, b.Feature, b.Stored);
    }

    public static bool NoteEquals(SignalkNote a, SignalkNote b)
    {
        if (ReferenceEquals(a, b)) return true;
        return a.Id == b.Id
            && a.Title == b.Title
            && a.Description == b.Description
            && a.MimeType == b.MimeType
            && a.Url == b.Url
            && a.CreatedAt == b.CreatedAt
            && PositionEquals(a.Position, b.Position)
            && StoredEquals(a.Stored, b.Stored);
    }

    public static bool RegionEquals(SignalkRegion a, SignalkRegion b)
    {
        if (ReferenceEquals(a, b)) return true;
        return a.Id == b.Id
            && a.Name == b.Name
            && a.Description == b.Description
            && a.IsHazard == b.IsHazard
            && a.CreatedAt == b.CreatedAt
            && a.CenterLat == b.CenterLat
            && a.CenterLon == b.CenterLon
            && a.RadiusMeters == b.RadiusMeters
            && OuterRingsEqual(a.OuterRings, b.OuterRings)
            && a.UnreadOutlines.SequenceEqual(b.UnreadOutlines)
            && FeatureAndStoredEqual(a.Feature, a.Stored, b.Feature, b.Stored);
    }

    private static bool FeatureAndStoredEqual(
        GeoJsonFeature? featureA, JsonElement? storedA, GeoJsonFeature? featureB, JsonElement? storedB) =>
        StoredEquals(storedA, storedB) && (storedA is not null || FeatureEquals(featureA, featureB));

    private static bool FeatureEquals(GeoJsonFeature? a, GeoJsonFeature? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return a.Type == b.Type
            && GeometryEquals(a.Geometry, b.Geometry)
            && PropertiesEquals(a.Properties, b.Properties);
    }

    private static bool GeometryEquals(GeoJsonGeometry? a, GeoJsonGeometry? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.Type != b.Type) return false;
        return JsonContentEquals(a.Coordinates, b.Coordinates);
    }

    private static bool PropertiesEquals(GeoJsonProperties? a, GeoJsonProperties? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return a.Name == b.Name
            && a.Description == b.Description
            && a.IsHazard == b.IsHazard
            && a.IsMob == b.IsMob
            && a.IsMobActive == b.IsMobActive
            && a.MobAlarmId == b.MobAlarmId
            && a.CreatedAt == b.CreatedAt
            && OptionalJsonEquals(a.CoordinatesMeta, b.CoordinatesMeta)
            && OptionalJsonEquals(a.OnaPlotter, b.OnaPlotter);
    }

    // Route point names / descriptions, or the mark of a temporary route:
    // another client may change only these (same geometry), and the tooltips
    // and lists must follow.
    private static bool OptionalJsonEquals(JsonElement? a, JsonElement? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return JsonContentEquals(a.Value, b.Value);
    }

    private static bool PositionEquals(NotePosition? a, NotePosition? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return a.Latitude == b.Latitude && a.Longitude == b.Longitude;
    }

    /// <summary>True when the server holds the same resource for both,
    /// however each spells its numbers.</summary>
    public static bool SameStored(IStoredResource a, IStoredResource b) => StoredEquals(a.Stored, b.Stored);

    // The resource as the server sent it: every field, including the
    // ones the models do not map. An edit writes it back to the server,
    // so a cache that missed another client's change to one would undo
    // it. The server's timestamp / $source stamps are no change (the REST
    // read carries them, a delta may not).
    private static bool StoredEquals(JsonElement? a, JsonElement? b)
    {
        if (a is not { } x || b is not { } y) return a is null && b is null;
        try { return EqualsBesidesStamps(x, y); }
        catch (InvalidOperationException) { return false; }   // a field name that is no valid Unicode
    }

    private static bool EqualsBesidesStamps(JsonElement x, JsonElement y)
    {
        if (x.ValueKind != JsonValueKind.Object || y.ValueKind != JsonValueKind.Object)
            return JsonContentEquals(x, y);
        int unmatched = 0;
        foreach (var p in x.EnumerateObject())
        {
            if (OnaPlotter.Services.Api.ResourceBodyMerge.IsServerStamp(p.Name)) continue;
            if (!y.TryGetProperty(p.Name, out var other) || !JsonContentEquals(p.Value, other)) return false;
            unmatched++;
        }
        foreach (var p in y.EnumerateObject())
        {
            if (!OnaPlotter.Services.Api.ResourceBodyMerge.IsServerStamp(p.Name)) unmatched--;
        }
        return unmatched == 0;
    }

    /// <summary>By content, so 1.0 and 1.00 are equal. The same bytes are
    /// the same content; most comparisons end there, and it is many times
    /// faster than <see cref="JsonElement.DeepEquals"/>. That one throws on
    /// text that is no valid Unicode and on a number whose exponent does
    /// not fit an int. Both count as a change: one such resource must not
    /// stop the refresh of the others.</summary>
    private static bool JsonContentEquals(JsonElement a, JsonElement b)
    {
        // Default JsonElement (ValueKind.Undefined): treat as equal so
        // a route document missing the geometry block doesn't bounce
        // through Changed every reconcile.
        if (a.ValueKind == JsonValueKind.Undefined && b.ValueKind == JsonValueKind.Undefined)
            return true;
        if (a.ValueKind != b.ValueKind) return false;
        if (JsonMarshal.GetRawUtf8Value(a).SequenceEqual(JsonMarshal.GetRawUtf8Value(b))) return true;
        try { return JsonElement.DeepEquals(a, b); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException) { return false; }
    }

    private static bool OuterRingsEqual(
        IReadOnlyList<double[][]> a,
        IReadOnlyList<double[][]> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var ra = a[i];
            var rb = b[i];
            if (ra.Length != rb.Length) return false;
            for (int j = 0; j < ra.Length; j++)
            {
                var pa = ra[j];
                var pb = rb[j];
                if (pa.Length != pb.Length) return false;
                for (int k = 0; k < pa.Length; k++)
                {
                    // Bitwise compare via != is correct for finite
                    // doubles; NaN coordinates aren't a thing in this
                    // codebase (parsed from JSON numbers, not user
                    // arithmetic) so the NaN != NaN edge case doesn't
                    // apply.
                    if (pa[k] != pb[k]) return false;
                }
            }
        }
        return true;
    }
}
