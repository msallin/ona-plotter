using OnaPlotter.Services.Js;

namespace OnaPlotter.Services.Settings;

/// <summary>
/// Narrow surface for the chart-engine choice and its boot guard,
/// read by <see cref="MapEngineFactory"/> and the Settings page.
///
/// <para>Narrow slice of <see cref="IAppSettings"/>.
/// </para>
/// </summary>
public interface IMapEngineSettings
{
    /// <summary>The persisted chart engine. Missing or unknown stored
    /// text reads as <see cref="MapEngineKind.Leaflet"/>.</summary>
    MapEngineKind MapEngine { get; }

    /// <summary>Consecutive boots of a non-Leaflet engine that never
    /// settled (<c>IMapEngineHealth.Settled</c>). Never negative.</summary>
    int MapEngineBootAttempts { get; }

    /// <summary>Persist the engine and notify; takes effect on the next
    /// page load.</summary>
    Task SetMapEngineAsync(MapEngineKind value);

    /// <summary>Persist the engine without notifying: the boot guard's
    /// revert to Leaflet runs during the Map page's boot, where a
    /// settings fan-out would re-apply every map setting.</summary>
    Task SetMapEngineQuietAsync(MapEngineKind value);

    /// <summary>Persist the attempt counter without notifying: no
    /// subscriber reads it live, and a settings fan-out during the
    /// Map page's boot would re-apply every map setting. False when it
    /// could not be stored (a full storage); the counter then keeps its
    /// value.</summary>
    Task<bool> SetMapEngineBootAttemptsAsync(int value);
}
