using System.Text.Json.Serialization;

namespace OnaPlotter.Models;

/// <summary>
/// In-progress route edit serialised to localStorage. Captures
/// everything needed to resume the edit on a fresh page load:
/// the coords ([lat, lon] pairs), the helm-typed name, and the source route's
/// id when editing an existing route in place. The save instant is recorded
/// so the restore prompt can say "from 12 minutes ago" rather than just "your
/// last session".
/// </summary>
/// <param name="RouteId">Source route id when the draft is editing an
/// existing server-stored route. Null when the helm was
/// building a fresh route. The restore flow reads this to
/// decide whether to enter "edit existing" or "create new"
/// mode.</param>
/// <param name="Name">Helm-typed route name. May be empty (the save
/// flow stamps a date-default if so). Round-tripped so
/// re-restored drafts pick up where the helm left off in the
/// name field too.</param>
/// <param name="Coords">Vertex list in [lat, lon] order. Kept as a flat double[][]
/// (not a typed wrapper) so it round-trips through System.Text.Json
/// without a custom converter.</param>
/// <param name="SavedAtIso">UTC instant the draft was last persisted, ISO
/// 8601, for the "from N minutes ago" hint on the restore prompt. A string, so
/// that the JSON round trip is explicit and does not depend on DateTime
/// parsing.</param>
/// <param name="PointMeta">Per-point names and descriptions (the route's
/// coordinatesMeta), parallel to <see cref="Coords"/>, as they
/// stand after the edit. Null for a route without any, and for
/// drafts written before the field existed.</param>
/// <param name="Description">Route description carried through the edit so the
/// save doesn't blank it. Null when the route has none.</param>
/// <param name="Id">The edit the draft belongs to; null for a draft written
/// before the field existed. The store holds one draft per
/// edit.</param>
/// <param name="OpenedName">The route's name when the edit started; null for a draft
/// written before the field existed.</param>
/// <param name="OpenedCoords">The route's points when the edit started, in the form of
/// <see cref="Coords"/>: they tell whether another client changed them
/// since. Null like <see cref="OpenedName"/>.</param>
/// <param name="SentCoords">The points that earlier saves of the edit sent and the server
/// may have, each in the form of <see cref="Coords"/>; null without
/// any.</param>
/// <param name="WritesName">Whether the save the draft is kept for writes the name, which
/// may be the opened one written back.</param>
/// <param name="WritesCoords">Whether that save writes the points, likewise.</param>
/// <param name="CopyOf">Id of the route that a new one is a copy of, which has the
/// altitudes and other data that the draft has not. Null for a draft that
/// is saved over its route, and for one that is a copy of none.</param>
/// <param name="Taken">Stamped anew each time a tab takes the draft to restore or
/// discard it, so that another one that offers it as it was finds it
/// taken. Null for one nobody took.</param>
/// <param name="NewRoute">The new route or copy of the edit that the server may have;
/// null for an edit without one, and for a draft written before the field
/// existed.</param>
public sealed record RouteDraft(
    [property: JsonPropertyName("routeId")] string? RouteId,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("coords")] double[][] Coords,
    [property: JsonPropertyName("savedAt")] string SavedAtIso,
    [property: JsonPropertyName("pointMeta")] RoutePointMeta?[]? PointMeta = null,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("openedName")] string? OpenedName = null,
    [property: JsonPropertyName("openedCoords")] double[][]? OpenedCoords = null,
    [property: JsonPropertyName("sentCoords")] double[][][]? SentCoords = null,
    [property: JsonPropertyName("writesName")] bool WritesName = false,
    [property: JsonPropertyName("writesCoords")] bool WritesCoords = false,
    [property: JsonPropertyName("copyOf")] string? CopyOf = null,
    [property: JsonPropertyName("taken")] string? Taken = null,
    [property: JsonPropertyName("newRoute")] NewRouteDraft? NewRoute = null);

/// <summary>A new route whose save the server is not known to have answered, so
/// that the next save finds it.</summary>
/// <param name="Id">Where it is.</param>
/// <param name="Sent">What its saves sent, that of the draft too.</param>
/// <param name="IsOriginalLost">Whether it was made without the data of its
/// original, which was gone or of no use.</param>
public sealed record NewRouteDraft(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("sent")] SentRoute[] Sent,
    [property: JsonPropertyName("originalLost")] bool IsOriginalLost = false);

/// <summary>The name and the points ([lat, lon] pairs) a save sent.</summary>
public sealed record SentRoute(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("coords")] double[][] Coords);
