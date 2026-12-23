using System.Text.Json.Serialization;

namespace OnaPlotter.Models;

/// <summary>
/// In-progress route edit serialised to localStorage. Captures
/// everything needed to resume the edit on a fresh page load:
/// the coords (lat/lon pairs, Leaflet order), the helm-typed name,
/// and the source route's id when editing an existing route in
/// place. The save instant is recorded so the restore prompt can
/// say "from 12 minutes ago" rather than just "your last session".
/// </summary>
public sealed record RouteDraft(
    /// <summary>Source route id when the draft is editing an
    /// existing server-stored route. Null when the helm was
    /// building a fresh route. The restore flow reads this to
    /// decide whether to enter "edit existing" or "create new"
    /// mode.</summary>
    [property: JsonPropertyName("routeId")] string? RouteId,
    /// <summary>Helm-typed route name. May be empty (the save
    /// flow stamps a date-default if so). Round-tripped so
    /// re-restored drafts pick up where the helm left off in the
    /// name field too.</summary>
    [property: JsonPropertyName("name")] string? Name,
    /// <summary>Vertex list in Leaflet [lat, lon] order. Kept as
    /// a flat double[][] (not a typed wrapper) so it round-trips
    /// through System.Text.Json without a custom converter.</summary>
    [property: JsonPropertyName("coords")] double[][] Coords,
    /// <summary>UTC instant the draft was last persisted, ISO
    /// 8601. Used for the "from N minutes ago" hint on the
    /// restore prompt. String (not DateTime) because the JSON
    /// round-trip stays explicit - DateTime parsing modes have
    /// bitten this codebase before.</summary>
    [property: JsonPropertyName("savedAt")] string SavedAtIso,
    /// <summary>Per-point names and descriptions (the route's
    /// coordinatesMeta), parallel to <see cref="Coords"/>, as they
    /// stand after the edit. Null for a route without any, and for
    /// drafts written before the field existed.</summary>
    [property: JsonPropertyName("pointMeta")] RoutePointMeta?[]? PointMeta = null,
    /// <summary>Route description carried through the edit so the
    /// save doesn't blank it. Null when the route has none.</summary>
    [property: JsonPropertyName("description")] string? Description = null,
    /// <summary>The edit the draft belongs to; null for a draft written
    /// before the field existed. The store holds one draft per
    /// edit.</summary>
    [property: JsonPropertyName("id")] string? Id = null,
    /// <summary>The route's name when the edit started; null for a draft
    /// written before the field existed.</summary>
    [property: JsonPropertyName("openedName")] string? OpenedName = null,
    /// <summary>The route's points when the edit started, in the form of
    /// <see cref="Coords"/>: they tell whether another client changed them
    /// since. Null like <see cref="OpenedName"/>.</summary>
    [property: JsonPropertyName("openedCoords")] double[][]? OpenedCoords = null,
    /// <summary>The points that earlier saves of the edit sent and the server
    /// may have, each in the form of <see cref="Coords"/>; null without
    /// any.</summary>
    [property: JsonPropertyName("sentCoords")] double[][][]? SentCoords = null,
    /// <summary>Whether the save the draft is kept for writes the name, which
    /// may be the opened one written back.</summary>
    [property: JsonPropertyName("writesName")] bool WritesName = false,
    /// <summary>Whether that save writes the points, likewise.</summary>
    [property: JsonPropertyName("writesCoords")] bool WritesCoords = false,
    /// <summary>Id of the route that a new one is a copy of, which has the
    /// altitudes and other data that the draft has not. Null for a draft that
    /// is saved over its route, and for one that is a copy of none.</summary>
    [property: JsonPropertyName("copyOf")] string? CopyOf = null,
    /// <summary>Stamped anew each time a tab takes the draft to restore or
    /// discard it, so that another one that offers it as it was finds it
    /// taken. Null for one nobody took.</summary>
    [property: JsonPropertyName("taken")] string? Taken = null,
    /// <summary>The new route or copy of the edit that the server may have;
    /// null for an edit without one, and for a draft written before the field
    /// existed.</summary>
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

/// <summary>The name and the points (Leaflet order) a save sent.</summary>
public sealed record SentRoute(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("coords")] double[][] Coords);
