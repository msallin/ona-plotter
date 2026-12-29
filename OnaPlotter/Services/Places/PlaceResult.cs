using System.Text.Json.Serialization;

namespace OnaPlotter.Services.Places;

/// <summary>
/// One row in the place-search dropdown. Provider-agnostic so the
/// caller (the topbar SearchBox component) doesn't have to know
/// whether the row came from Photon, Nominatim, or an own-data
/// store like waypoints / regions / notes.
/// </summary>
/// <param name="Name">Short label - typically the place's primary
/// name. Used as the dropdown row's leading text.</param>
/// <param name="DisplayLabel">Longer human label combining name +
/// city + country (or own-data type + parent context). Renders as
/// the secondary line under <see cref="Name"/>.</param>
/// <param name="Lat">WGS-84 latitude.</param>
/// <param name="Lon">WGS-84 longitude.</param>
/// <param name="Source">Where the row comes from.</param>
public sealed record PlaceResult(
    string Name,
    string DisplayLabel,
    double Lat,
    double Lon,
    PlaceSource Source);

/// <summary>Who found a place: an online geocoder, or the helm's own stored
/// places. Stored by name with the cached searches.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PlaceSource>))]
public enum PlaceSource
{
    Photon,
    Nominatim,
    Waypoint,
    Note,
    Region,
}
