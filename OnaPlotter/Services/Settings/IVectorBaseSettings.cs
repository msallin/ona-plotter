namespace OnaPlotter.Services.Settings;

/// <summary>
/// Narrow surface for the vector base map, an experimental reference map
/// from OpenStreetMap.
///
/// <para>Narrow slice of <see cref="IAppSettings"/>.</para>
/// </summary>
public interface IVectorBaseSettings
{
    /// <summary>Lists the map with the charts. Default off; nothing is asked
    /// of its tile server then.</summary>
    bool VectorBasePrototype { get; }

    /// <summary>The map's last good tile address, kept between starts so the
    /// map has one before the internet is there; empty for none.</summary>
    string VectorBaseTileUrl { get; }

    Task SetVectorBasePrototypeAsync(bool value);

    /// <summary>Raises no <see cref="IAppSettings.OnSettingsChanged"/>.</summary>
    Task SetVectorBaseTileUrlAsync(string value);
}
