using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>
/// Thin client for the REST API exposed by
/// <a href="https://github.com/sbender9/signalk-buddylist-plugin">
/// sbender9/signalk-buddylist-plugin</a>. The plugin is optional:
/// <see cref="GetAllAsync"/> answers null without it.
/// </summary>
public interface IBuddyListApi
{
    /// <summary>
    /// Returns the current buddy list, or null if the plugin is not
    /// installed or the request fails. Wraps a GET to <see cref="SignalKUrls.BuddiesPath"/>.
    /// </summary>
    Task<IReadOnlyList<SignalkBuddy>?> GetAllAsync(CancellationToken ct = default);

    /// <summary>Adds a buddy by its SignalK URN (e.g.
    /// <c>urn:mrn:imo:mmsi:338246284</c>) and friendly name. <see cref="ApiResult.Error"/>
    /// carries the server's rejection reason (auth, unknown urn, etc.)
    /// when the write fails.</summary>
    Task<ApiResult> AddAsync(string urn, string name, CancellationToken ct = default);

    /// <summary>Removes a buddy by URN. Same return contract as
    /// <see cref="AddAsync"/>.</summary>
    Task<ApiResult> RemoveAsync(string urn, CancellationToken ct = default);
}
