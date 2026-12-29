using System.Text.Json.Serialization;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Json;

/// <summary>
/// Source-generated <see cref="JsonSerializerContext"/> for what the app
/// reads and writes besides the Signal K REST API
/// (<see cref="SignalkJsonContext"/>) and the GeoJSON it exports
/// (<see cref="OnaGeoJsonContext"/>, indented): the WebSocket messages, the
/// login, what is kept in localStorage, other services' answers and the
/// objects page functions return (<see cref="Js.JsAnswer"/>). Compact, and a
/// null member is written.
///
/// <para>
/// <b>Adding a new type</b> (the common contributor task): drop a
/// <c>[JsonSerializable(typeof(T))]</c> line below and use
/// <c>OnaJsonContext.Default.T</c> (where <c>T</c> is the property
/// name the generator gives it) at the call site. Also add a round-trip
/// case to <c>OnaJsonContextTests</c> so a silent regression on the
/// converter (e.g. a future generator upgrade dropping a property
/// attribute) surfaces in CI.
/// </para>
///
/// <para>
/// The compile-time converters need no reflection, so the app stays
/// trimmable, and <see cref="SignalkDelta"/>, read once per WebSocket
/// frame, costs no metadata lookup.
/// </para>
/// </summary>
// PropertyNameCaseInsensitive: AuthApi needs it so a server that
// capitalises LoginStatus fields still parses, and so do the records that
// name no member (the page's probes, OpenFreeMap's TileJSON), which would
// otherwise read every value as its default.
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(SignalkDelta))]
[JsonSerializable(typeof(LoginStatus))]
[JsonSerializable(typeof(LoginResult))]
[JsonSerializable(typeof(RouteDraft))]
[JsonSerializable(typeof(List<RouteDraft>))]
[JsonSerializable(typeof(SnoozedTarget[]))]
[JsonSerializable(typeof(OnaPlotter.Services.Mob.PendingRaise[]))]
[JsonSerializable(typeof(OnaPlotter.Services.Mob.PendingAlarmClear[]))]
[JsonSerializable(typeof(OnaPlotter.Services.Mob.PendingPinDeactivate[]))]
[JsonSerializable(typeof(OnaPlotter.Services.Mob.PendingClear[]))]
[JsonSerializable(typeof(OnaPlotter.Services.Mob.PendingPin[]))]
[JsonSerializable(typeof(OnaPlotter.Services.Mob.KnownMob[]))]
[JsonSerializable(typeof(OnaPlotter.Services.Mob.ResolvedMobPosition[]))]
[JsonSerializable(typeof(OnaPlotter.Services.Alarms.AnchorIncompleteRecord))]
[JsonSerializable(typeof(OnaPlotter.Services.Alarms.PublishedAlarm[]))]
[JsonSerializable(typeof(SignalkSubscribeRequest))]
[JsonSerializable(typeof(SignalkRequestQuery))]
// Place-search wire shapes. PhotonResponse is the primary geocoder
// client's deserialise target; NominatimResult[] is the fallback
// geocoder's; CachedQuery[] is the localStorage round-trip
// for PlaceSearchCache.
[JsonSerializable(typeof(OnaPlotter.Services.Places.PhotonResponse))]
[JsonSerializable(typeof(OnaPlotter.Services.Places.NominatimResult[]))]
[JsonSerializable(typeof(OnaPlotter.Services.Places.CachedQuery[]))]
// Marine-POI wire shapes. OverpassResponse is the Overpass API client's
// deserialise target; MarinePoi[] is the localStorage round-trip for
// MarinePoiCache.
[JsonSerializable(typeof(OnaPlotter.Services.Pois.OverpassResponse))]
[JsonSerializable(typeof(OnaPlotter.Models.MarinePoi[]))]
// The vector base map's tile address.
[JsonSerializable(typeof(OnaPlotter.Services.Map.OpenFreeMapTileJson))]
// What page functions return.
[JsonSerializable(typeof(NavigatorProbe))]
[JsonSerializable(typeof(ScreenProbe))]
internal sealed partial class OnaJsonContext : JsonSerializerContext
{
}
