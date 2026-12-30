using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// The routes of a server, as far as a test sets them up: reads answer from
/// <see cref="Routes"/> and <see cref="CoordsByHref"/>, and a change nobody set
/// up with its hook throws.
/// </summary>
internal sealed class FakeRouteApi : IRouteApi
{
    public List<SignalkRoute> Routes { get; } = [];
    /// <summary>Lines of routes a test gives as geometry only.</summary>
    public Dictionary<string, double[][]?> CoordsByHref { get; } = [];
    public Dictionary<string, RoutePointMeta?[]?> MetaByHref { get; } = [];
    /// <summary>Hrefs the server says it does not have, with
    /// <see cref="MissingStatus"/>.</summary>
    public HashSet<string> Missing { get; } = [];
    public int MissingStatus { get; set; } = 404;

    public int LoadCount { get; private set; }
    /// <summary>Runs before the list is answered, to hold it back or fail
    /// it.</summary>
    public Func<Task>? LoadHook { get; set; }
    public async Task<ResourceList<SignalkRoute>> GetAllAsync(CancellationToken ct = default)
    {
        LoadCount++;
        if (LoadHook is { } hook) await hook();
        return [.. Routes];
    }

    public int GeometryCount { get; private set; }
    /// <summary>Runs before a geometry is answered, to hold it back or fail
    /// it.</summary>
    public Func<Task>? GeometryHook { get; set; }
    public async Task<ApiResult<RouteGeometry>> GetGeometryAsync(string href, CancellationToken ct = default)
    {
        GeometryCount++;
        if (GeometryHook is { } hook) await hook();
        if (Missing.Contains(href)) return ApiResult<RouteGeometry>.Fail("gone", MissingStatus);
        if (CoordsByHref.GetValueOrDefault(href) is { } coords)
            return ApiResult<RouteGeometry>.Ok(new(coords, MetaByHref.GetValueOrDefault(href)));
        return Routes.Find(r => r.Id == SignalKUrls.ExtractRouteId(href)) is { } route
            ? RouteGeometry.Of(route)
            : ApiResult<RouteGeometry>.Fail("down", 503);
    }

    public Task<ApiResult<SignalkRoute>> GetAsync(string id, CancellationToken ct = default) =>
        Task.FromResult(Routes.Find(r => r.Id == id) is { } route
            ? ApiResult<SignalkRoute>.Ok(route)
            : ApiResult<SignalkRoute>.Fail("not found", 404));

    /// <summary>The server's answer to a create, by id and name.</summary>
    public Func<string, string, ResourceWriteResult<SignalkRoute>>? CreateHook { get; set; }
    /// <summary>The line of the last route created.</summary>
    public double[][] CreatedLatLon { get; private set; } = [];
    public Task<ResourceWriteResult<SignalkRoute>> CreateAsync(string id, string name, double[][] coordsLatLon,
        IReadOnlyList<RoutePointMeta?>? pointMeta = null, string? description = null, SignalkRoute? copyOf = null,
        CancellationToken ct = default)
    {
        if (CreateHook is not { } hook) throw new NotSupportedException("create");
        CreatedLatLon = coordsLatLon;
        return Task.FromResult(hook(id, name));
    }

    public Task<ResourceWriteResult<SignalkRoute>> CreateAsync(string id, JsonObject body, CancellationToken ct = default) =>
        throw new NotSupportedException("create");

    /// <summary>Runs before a change is answered.</summary>
    public Func<RouteChanges, Task>? UpdateHook { get; set; }
    public async Task<ResourceWriteResult<SignalkRoute>> UpdateAsync(SignalkRoute stored, RouteChanges changes,
        CancellationToken ct = default)
    {
        if (UpdateHook is not { } hook) throw new NotSupportedException("update");
        await hook(changes);
        return ResourceWriteResult<SignalkRoute>.Stored(stored);
    }

    public Func<string, ApiResult>? DeleteHook { get; set; }
    public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default) =>
        Task.FromResult(DeleteHook is { } hook ? hook(id) : throw new NotSupportedException("delete"));

    /// <summary>A <see cref="CreateHook"/> that stores what it is
    /// given.</summary>
    public static ResourceWriteResult<SignalkRoute> Stores(string id, string name) =>
        ResourceWriteResult<SignalkRoute>.Stored(new SignalkRoute { Id = id, Name = name });
}
