using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>Scriptable <see cref="ICurrentsApi"/>: records what it was asked
/// for and answers from a settable function.</summary>
internal sealed class FakeCurrentsApi : ICurrentsApi
{
    /// <summary>The answer; by default one current in the middle of the
    /// area.</summary>
    public Func<GeoBounds, DateTime, ApiResult<IReadOnlyList<TidalCurrent>>> Grid { get; set; } =
        (area, _) => Ok(new TidalCurrent((area.South + area.North) / 2, (area.West + area.East) / 2, 1, 2));

    /// <summary>While set, an answer waits for it, or for the caller to give
    /// up.</summary>
    public TaskCompletionSource? Pending { get; set; }

    public List<(GeoBounds Area, DateTime TimeUtc, int MaxPoints)> Calls { get; } = [];

    /// <summary>Requests given up by the caller.</summary>
    public int Cancelled { get; private set; }

    public static ApiResult<IReadOnlyList<TidalCurrent>> Ok(params TidalCurrent[] currents) =>
        ApiResult<IReadOnlyList<TidalCurrent>>.Ok(currents);

    public static ApiResult<IReadOnlyList<TidalCurrent>> Fail(int? status) =>
        ApiResult<IReadOnlyList<TidalCurrent>>.Fail("failed", status);

    public async Task<ApiResult<IReadOnlyList<TidalCurrent>>> GetGridAsync(GeoBounds area, DateTime timeUtc, int maxPoints,
        CancellationToken ct = default)
    {
        Calls.Add((area, timeUtc, maxPoints));
        if (Pending is { } pending)
        {
            var answer = pending.Task.WaitAsync(ct);
            // Runs before the wait ends: the last one registered is called first.
            using var _ = ct.Register(() => Cancelled++);
            await answer;
        }
        return Grid(area, timeUtc);
    }
}
