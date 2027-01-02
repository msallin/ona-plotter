using OnaPlotter.Engine;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>Reads the points of interest of the signalk-crows-nest plugin
/// (0.19 or newer) over the server's notes API.</summary>
public interface ICrowsNestNotesApi
{
    /// <summary>Whether the plugin provides notes. A server before v2.12 does
    /// not tell its providers: <c>Ok(false)</c>.</summary>
    Task<ApiResult<bool>> IsPresentAsync(CancellationToken ct = default);

    /// <summary>The points of <paramref name="box"/>, which may lie across the
    /// antimeridian. A source that is too slow is missing, and nothing says
    /// so. 404 when the plugin is gone.</summary>
    Task<ApiResult<CrowsNestAnswer>> GetPointsAsync(GeoBounds box, CancellationToken ct = default);

    /// <summary>The details of one point; 404 also for an error of the
    /// plugin.</summary>
    Task<ApiResult<CrowsNestDetail>> GetDetailAsync(string id, CancellationToken ct = default);
}
