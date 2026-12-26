using OnaPlotter.Engine;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>
/// Client for the tidal currents of the <c>signalk-tidal-currents</c> plugin
/// (0.4.0 or newer), which works them out from the datasets on the server, so
/// also without internet.
/// </summary>
public interface ICurrentsApi
{
    /// <summary>The currents of <paramref name="area"/> at
    /// <paramref name="timeUtc"/>, on a grid the plugin chooses: at most
    /// <paramref name="maxPoints"/> places, those on land counted, and some just
    /// outside of it. Empty where the datasets have none.
    /// <see cref="CurrentsApi.ClassifyFailure"/> sorts a failure.</summary>
    /// <param name="area">Must not cross the antimeridian: West &lt;
    /// East.</param>
    /// <param name="maxPoints">1 or more; the plugin takes 0 for its
    /// maximum.</param>
    Task<ApiResult<IReadOnlyList<TidalCurrent>>> GetGridAsync(GeoBounds area, DateTime timeUtc, int maxPoints,
        CancellationToken ct = default);
}
