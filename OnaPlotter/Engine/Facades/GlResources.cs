using OnaPlotter.Services.Js;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// <see cref="IMapResourceJs"/> on the engine: waypoints go to the waypoint
/// layer, notes, regions and the circle preview to the notes-and-regions
/// layer (<see cref="GlMapLayers"/>).
/// </summary>
public sealed class GlResources(GlMapLayerRoute layers) : IMapResourceJs
{
    private GlMapLayers L => layers.Current;

    public Task AddWaypointMarkerAsync(string id, double? lat, double? lon, string? name, string? createdAtIso, bool isMob,
        bool isActive) =>
        L.Waypoints.AddWaypointMarkerAsync(id, lat, lon, name, createdAtIso, isMob, isActive);

    public Task RemoveWaypointMarkerAsync(string id) => L.Waypoints.RemoveWaypointMarkerAsync(id);

    public Task AddNoteMarkerAsync(string id, double lat, double lon, string? title, string? description,
        string? createdAtIso) =>
        L.NotesRegions.AddNoteMarkerAsync(id, lat, lon, title, description, createdAtIso);

    public Task RemoveNoteMarkerAsync(string id) => L.NotesRegions.RemoveNoteMarkerAsync(id);
    public Task ClearNotesAsync() => L.NotesRegions.ClearNotesAsync();
    public Task OpenNotePopupAsync(string id) => L.NotesRegions.OpenNotePopupAsync(id);

    public Task AddRegionAsync(string id, IReadOnlyList<double[][]> rings, string? title, string? description,
        bool isHazard, double areaSqM, double? centerLat, double? centerLon, double? radiusMeters,
        string? createdAtIso) =>
        L.NotesRegions.AddRegionAsync(id, rings, title, description, isHazard, areaSqM, centerLat, centerLon, radiusMeters,
            createdAtIso);

    public Task RemoveRegionAsync(string id) => L.NotesRegions.RemoveRegionAsync(id);
    public Task ClearRegionsAsync() => L.NotesRegions.ClearRegionsAsync();
    public Task FocusRegionAsync(string id, double[][] firstRing, FitInsets insets) =>
        L.NotesRegions.FocusRegionAsync(id, firstRing, insets);

    public Task SetCirclePreviewAsync(double lat, double lon, double radiusMeters) =>
        L.NotesRegions.SetCirclePreviewAsync(lat, lon, radiusMeters);

    public Task ClearCirclePreviewAsync() => L.NotesRegions.ClearCirclePreviewAsync();
}
