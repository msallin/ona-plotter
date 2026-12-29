using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Map;

/// <summary>How a new region is entered: a circle around a place, or a polygon
/// drawn on the chart.</summary>
public enum RegionShape { Circle, Polygon }

/// <summary>What the helm enters in the dialog for a new region. One object for
/// each time the dialog is opened.</summary>
/// <param name="lat">Where it was asked for: a circle's center.</param>
/// <param name="lon">Its longitude.</param>
/// <param name="shape">The shape the dialog opens with.</param>
public sealed class RegionDraft(double lat, double lon, RegionShape shape)
{
    private const double DefaultRadiusMeters = 250;

    /// <summary>The sizes of anchorages, watch areas and no-go zones, so that
    /// none has to be typed.</summary>
    public static IReadOnlyList<double> RadiusPresets { get; } =
        [100, DefaultRadiusMeters, 500, Format.MetersPerNm, 2 * Format.MetersPerNm];

    /// <summary>The id of the region the dialog creates, the same however often
    /// its save is tried.</summary>
    public string Id { get; } = ResourceId.New();

    public double Lat { get; } = lat;

    public double Lon { get; } = lon;

    public RegionShape Shape { get; set; } = shape;

    public string Title { get; set; } = "";

    public string Description { get; set; } = "";

    public double RadiusMeters { get; set; } = DefaultRadiusMeters;

    /// <summary>An alarm sounds while own ship is inside.</summary>
    public bool IsHazard { get; set; }

    /// <summary>What the helm can change of a circle, as it is now.</summary>
    public (string Title, string Description, double RadiusMeters, bool IsHazard) Entered =>
        (Title, Description, RadiusMeters, IsHazard);
}
