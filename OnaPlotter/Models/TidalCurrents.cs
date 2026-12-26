namespace OnaPlotter.Models;

/// <summary>A current at a place, for the time it was asked for.</summary>
/// <param name="Lat">Decimal degrees.</param>
/// <param name="Lon">Decimal degrees.</param>
/// <param name="SpeedMs">The drift.</param>
/// <param name="DirectionRad">The set: where the water goes to, from true
/// north.</param>
public readonly record struct TidalCurrent(double Lat, double Lon, float SpeedMs, float DirectionRad);

/// <summary>Why no currents came.</summary>
public enum CurrentsFailure
{
    /// <summary>404: the plugin is missing, off, or older than its
    /// grid.</summary>
    NoPlugin,
    /// <summary>503: the plugin has no dataset loaded.</summary>
    NoData,
    /// <summary>401 or 403: the server wants a login.</summary>
    Auth,
    /// <summary>Anything else, a transport failure and a timeout
    /// included.</summary>
    Transient,
}
