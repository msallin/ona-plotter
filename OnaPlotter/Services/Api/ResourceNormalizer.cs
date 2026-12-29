using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>
/// Turns a deserialised SignalK resource into the shape the helm-facing
/// surface consumes. The REST clients (<c>*Api.GetAllAsync</c>) and the
/// WebSocket delta handlers in <c>ResourceStore</c> both go through
/// these, so a resource looks the same whichever path delivered it.
/// A method returns null when the resource can't be rendered and must be
/// dropped; a region never is.
/// </summary>
internal static class ResourceNormalizer
{
    /// <summary>Deserialises one resource object and keeps
    /// <paramref name="value"/> as its <see cref="IStoredResource.Stored"/>
    /// JSON, so an edit can write back what the typed view leaves out.
    /// <paramref name="value"/> must outlive the model: pass an element
    /// the caller owns (a deserialised <see cref="JsonElement"/>
    /// or a <see cref="JsonElement.Clone"/>). Throws
    /// <see cref="JsonException"/> for a value that is
    /// not the model's shape. The REST reads and the WebSocket deltas both
    /// come through here, so a resource parses alike on both paths.</summary>
    public static T? Read<T>(JsonElement value, JsonTypeInfo<T> type) where T : class, IStoredResource
    {
        var model = value.Deserialize(type);
        if (model is not null) model.Stored = value;
        return model;
    }

    /// <summary><see cref="Read{T}"/> for a route.</summary>
    public static SignalkRoute? ReadRoute(JsonElement value) => Read(value, SignalkJsonContext.Default.SignalkRoute);

    /// <summary><see cref="Read{T}"/> for a waypoint.</summary>
    public static SignalkWaypoint? ReadWaypoint(JsonElement value) => Read(value, SignalkJsonContext.Default.SignalkWaypoint);

    /// <summary><see cref="Read{T}"/> for a note.</summary>
    public static SignalkNote? ReadNote(JsonElement value) => Read(value, SignalkJsonContext.Default.SignalkNote);

    /// <summary>Stamps the id; only LineString routes are rendered.</summary>
    public static SignalkRoute? Route(string id, SignalkRoute route)
    {
        route.Id = id;
        return route.Feature?.Geometry?.Type is "LineString" ? route : null;
    }

    /// <summary>Stamps the id and lifts the point coordinates,
    /// description and MOB metadata onto the flat projection fields.</summary>
    public static SignalkWaypoint Waypoint(string id, SignalkWaypoint wp)
    {
        wp.Id = id;
        if (wp.Feature?.Geometry?.Coordinates is { } coords
            && coords.ToLatLonPoint() is { } latLon)
        {
            wp.Latitude = latLon.Latitude;
            wp.Longitude = latLon.Longitude;
        }
        wp.LiftFromFeatureProperties();
        return wp;
    }

    /// <summary>Stamps the id; notes without a position (region or
    /// geohash references), or with one that is not on the chart, aren't
    /// renderable and are dropped.</summary>
    public static SignalkNote? Note(string id, SignalkNote note)
    {
        if (note.Position is not { } at || !ChartPosition.IsValid(at.Latitude, at.Longitude)) return null;
        note.Id = id;
        return note;
    }

    /// <summary>Stamps the id and fills <c>OuterRings</c> with
    /// <c>[lat, lon]</c> rings (the wire carries GeoJSON
    /// <c>[lon, lat]</c>) that are valid outlines. A region with none, or
    /// only some (<see cref="SignalkRegion.IsPartial"/>), takes the place of
    /// its earlier version all the same: the hazard alarm must not go on by
    /// an outline the server no longer has, and the helm is told of what is
    /// missing (<c>RegionFlawNotices</c>). It is a hazard when either copy of
    /// the mark says so: a false alarm is seen, a missing one is not.</summary>
    public static SignalkRegion Region(string id, SignalkRegion region)
    {
        region.Id = id;
        region.IsHazard |= region.Feature?.Properties?.IsHazard == true;
        if (region.Feature?.Geometry is { Coordinates: { } coords } geometry)
        {
            region.OuterRings = RegionRing.ExtractOuterRings(coords, geometry.Type, out var unread);
            region.UnreadOutlines = unread;
        }
        return region;
    }

    /// <summary><see cref="Read{T}"/> for a region, which where that throws
    /// comes back with what of its outline, hazard mark and name can be read:
    /// one bad field must not cost a hazard its alarm. It is a hazard unless
    /// its fields can be read and have no mark, or one that says no.</summary>
    public static SignalkRegion ReadRegion(JsonElement value)
    {
        try
        {
            if (Read(value, SignalkJsonContext.Default.SignalkRegion) is { } whole) return whole;
        }
        catch (JsonException) { }
        var region = new SignalkRegion { Stored = value, IsHazard = true };
        if (value.ValueKind != JsonValueKind.Object) return region;
        try
        {
            var feature = value.Field("feature");
            var geometry = feature.Field("geometry");
            if (geometry.Field("type") is { ValueKind: JsonValueKind.String } type)
            {
                region.Feature = new GeoJsonFeature
                {
                    Geometry = new GeoJsonGeometry { Type = type.GetString()!, Coordinates = geometry.Field("coordinates") },
                };
            }
            region.IsHazard = value.IsMarkedHazard() || feature.Field("properties").IsMarkedHazard();
            if (value.Field("name") is { ValueKind: JsonValueKind.String } name) region.Name = name.GetString();
        }
        catch (InvalidOperationException) { } // Text that is no valid Unicode.
        return region;
    }
}
