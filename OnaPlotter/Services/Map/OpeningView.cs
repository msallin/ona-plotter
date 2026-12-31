using OnaPlotter.Services.Settings;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Where the chart opens: the view the helm left, else the boat, else the
/// world until the first fix.
/// </summary>
public readonly record struct OpeningView(double Lat, double Lon, int Zoom)
{
    /// <summary>The zoom the boat is shown at when no view was saved.</summary>
    public const int BoatZoom = 14;

    /// <summary>The whole world, for want of anything better.</summary>
    public static OpeningView World => new(0, 0, 3);

    // Degrees. A resize moves the centre by part of a pixel, and at the
    // world's zoom a pixel is 0.18 degrees.
    private const double CentreTolerance = 0.5;

    // The zoom comes back as it was set, but for float noise.
    private const double ZoomTolerance = 1e-3;

    /// <summary>The view to open with. A saved world view counts as none:
    /// earlier versions saved it when the chart was opened without a
    /// position.</summary>
    public static OpeningView For(IPersistedView saved, double? boatLat, double? boatLon)
    {
        if (saved is { MapViewLat: { } lat, MapViewLon: { } lon, MapViewZoom: { } zoom } && !IsWorld(lat, lon, zoom))
            return new(lat, lon, zoom);
        return boatLat is { } bLat && boatLon is { } bLon ? new(bLat, bLon, BoatZoom) : World;
    }

    /// <summary>Whether this is the view the chart opens with for want of a
    /// position.</summary>
    public static bool IsWorld(double lat, double lon, double zoom) =>
        // The world is centred on 0, 0.
        Math.Abs(lat) < CentreTolerance && Math.Abs(lon) < CentreTolerance
        && Math.Abs(zoom - World.Zoom) < ZoomTolerance;
}
