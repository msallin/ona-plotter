using Microsoft.JSInterop;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services;

/// <summary>
/// What the helm can do with a trip of the History page: save it as a route,
/// download it, share it. Each asks what it has to and tells the outcome in a
/// toast. A visit of the page has its own.
/// <para>A trip comes with its points because a load may bring another track
/// while a question is open.</para>
/// </summary>
public sealed class TripActions(
    ResourceStore resources,
    IConfirmationService confirmations,
    IToastService toasts,
    FileDownload downloads,
    ShareService sharing,
    IMapDisplaySettings settings,
    IUnitPreferences units)
{
    private const string Gpx = "GPX", GeoJson = "GeoJSON";
    private const string Speed = "Speed", Course = "Course", Depth = "Depth";

    // The ids of the routes whose save did not go through, by the start of the
    // trip: the server may have one all the same, and the next try writes over
    // it.
    private readonly Dictionary<DateTime, string> _unsavedRouteIds = [];

    // The trip starts whose save is under way: a second one of the same trip
    // would write a route under the first one's id, or one more.
    private readonly HashSet<DateTime> _routeSaves = [];

    /// <summary>Stores the way of a trip as a route, under the name the helm
    /// gives it.</summary>
    public async Task SaveAsRouteAsync(TrackSegment trip, IReadOnlyList<TrackPoint> points)
    {
        string suggested = NameOf(trip);
        var distance = units.Current.Distance;
        var chosen = await confirmations.PromptAsync(
            $"Save this trip ({Format.TimeToGo(trip.Duration.TotalSeconds)}, "
            + $"{distance.Text(trip.DistanceMetres)} {distance.Symbol}) as a route. Name:",
            "Save",
            initialValue: suggested);
        if (chosen is null) return;
        string name = string.IsNullOrWhiteSpace(chosen) ? suggested : chosen;

        // A route needs the turns of the way, not every fix.
        var line = RouteSimplify.Rdp([.. points.Select(p => new[] { p.Latitude, p.Longitude })],
            RouteSimplify.TrackToRouteToleranceMeters);

        if (!_routeSaves.Add(trip.StartUtc))
        {
            toasts.Warning("This trip is being saved already");
            return;
        }
        if (!_unsavedRouteIds.TryGetValue(trip.StartUtc, out var id))
            _unsavedRouteIds[trip.StartUtc] = id = ResourceId.New();
        ResourceWriteResult<SignalkRoute> saved;
        try { saved = await resources.CreateRouteAsync(id, name, [.. line]); }
        catch (Exception ex) { toasts.LogException(ex, "Save route"); return; }
        finally { _routeSaves.Remove(trip.StartUtc); }
        if (!saved.Success)
        {
            string next = saved.Outcome == WriteOutcome.Unknown ? ". Saving again writes over it" : "";
            toasts.Error($"Save route failed: {saved.Error}{next}");
            return;
        }
        _unsavedRouteIds.Remove(trip.StartUtc);
        toasts.Success($"Saved as route '{name}'");
    }

    /// <summary>Downloads a trip in the format the helm picks.</summary>
    public async Task ExportAsync(TrackSegment trip, IReadOnlyList<TrackPoint> points)
    {
        // A colon is not for file names.
        string name = NameOf(trip).Replace(':', '-');
        string? content;
        string extension;
        switch (await confirmations.ChooseAsync("Export this trip as which format?", [Gpx, GeoJson]))
        {
            case Gpx:
                // The fields plotters read from a track, by Garmin's extension.
                // GeoJSON has no such custom, and gets the figures of the trip.
                var fields = await confirmations.MultiChooseAsync("Include which per-point fields in the GPX?",
                    [Speed, Course, Depth], defaults: [Speed, Course, Depth], confirmLabel: "Export");
                if (fields is null) return;
                extension = "gpx";
                content = ResourceExporter.TripGpx(name, points, new GpxTrackPointOptions(
                    Speed: fields.Contains(Speed), Course: fields.Contains(Course), Depth: fields.Contains(Depth)));
                break;
            case GeoJson:
                extension = "geojson";
                content = ResourceExporter.TripGeoJson(name, trip, points);
                break;
            default:
                return;
        }
        if (content is null)
        {
            toasts.Error("Couldn't build export - trip has no usable geometry.");
            return;
        }
        try
        {
            if (await downloads.SaveAsync(name, extension, content) is { } file) toasts.Success($"Exported {file}");
        }
        catch (JSException ex) { toasts.LogException(ex, "Export"); }
    }

    /// <summary>Shares the figures of a trip as a text: it mostly goes into a
    /// chat, where a line of coordinates says nothing.</summary>
    public Task ShareAsync(TrackSegment trip)
    {
        string name = NameOf(trip);
        return sharing.ShareTextAsync(name, TripSummary.Build(name, trip, settings.PositionFormat, units.Current));
    }

    private static string NameOf(TrackSegment trip) => $"Trip {trip.StartUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
}
