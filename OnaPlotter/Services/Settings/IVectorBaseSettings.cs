namespace OnaPlotter.Services.Settings;

/// <summary>
/// Narrow surface for the vector base map, a reference map from
/// OpenStreetMap.
///
/// <para>Narrow slice of <see cref="IAppSettings"/>.</para>
/// </summary>
public interface IVectorBaseSettings
{
    /// <summary>The map's last good tile address, kept between starts so the
    /// map has one before the internet is there; empty for none.</summary>
    string VectorBaseTileUrl { get; }

    /// <summary>Raises no <see cref="IAppSettings.OnSettingsChanged"/>.</summary>
    Task SetVectorBaseTileUrlAsync(string value);
}
