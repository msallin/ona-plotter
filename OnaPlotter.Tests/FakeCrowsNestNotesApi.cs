using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>A plugin a test sets up: what each request is answered with, and
/// which were made.</summary>
internal sealed class FakeCrowsNestNotesApi : ICrowsNestNotesApi
{
    public ApiResult<bool> Presence { get; set; } = ApiResult<bool>.Ok(true);
    public int PresenceReads { get; private set; }

    /// <summary>When set, the next presence read waits for it.</summary>
    public TaskCompletionSource<ApiResult<bool>>? PresenceGate { get; set; }

    public ApiResult<CrowsNestAnswer> Points { get; set; } = Answer();
    public List<GeoBounds> Boxes { get; } = [];
    public CancellationToken LastPointsToken { get; private set; }

    /// <summary>When set, a points request waits for it.</summary>
    public TaskCompletionSource<ApiResult<CrowsNestAnswer>>? Gate { get; set; }

    public Func<string, CancellationToken, Task<ApiResult<CrowsNestDetail>>> Detail { get; set; } =
        (_, _) => Task.FromResult(ApiResult<CrowsNestDetail>.Ok(new CrowsNestDetail([], IsNewer: false)));
    public List<string> DetailIds { get; } = [];

    public Task<ApiResult<bool>> IsPresentAsync(CancellationToken ct = default)
    {
        PresenceReads++;
        var gate = PresenceGate;
        PresenceGate = null;
        return gate?.Task ?? Task.FromResult(Presence);
    }

    public Task<ApiResult<CrowsNestAnswer>> GetPointsAsync(GeoBounds box, CancellationToken ct = default)
    {
        Boxes.Add(box);
        LastPointsToken = ct;
        return Gate?.Task ?? Task.FromResult(Points);
    }

    public Task<ApiResult<CrowsNestDetail>> GetDetailAsync(string id, CancellationToken ct = default)
    {
        DetailIds.Add(id);
        return Detail(id, ct);
    }

    public static CrowsNestPoint Point(string id, CrowsNestType type = CrowsNestType.Marina, double lat = 40.5,
        double lon = -74.5, string? name = null, string sources = "openseamap") =>
        new(id, type, lat, lon, name, sources, null, null);

    /// <summary>A list answer with these points, from the sources they name.</summary>
    public static ApiResult<CrowsNestAnswer> Answer(params CrowsNestPoint[] points) =>
        ApiResult<CrowsNestAnswer>.Ok(new CrowsNestAnswer(points,
            points.SelectMany(p => p.Sources.Split(',')).ToHashSet(StringComparer.Ordinal), IsCut: false));
}
