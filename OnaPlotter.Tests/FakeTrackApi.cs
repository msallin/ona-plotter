using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>The server's position history: <see cref="Points"/>, whatever
/// was asked for, unless <see cref="Answer"/> looks at the window and
/// the resolution. Null is a request that fails.</summary>
internal sealed class FakeTrackApi : ITrackApi
{
    public TrackPoint[]? Points { get; set; }
    public Func<TimeSpan, TimeSpan, TrackPoint[]?>? Answer { get; set; }
    /// <summary>Holds the answers to the requests made from here on back
    /// until it is done.</summary>
    public Task Gate { get; set; } = Task.CompletedTask;
    /// <summary>A request goes on after it was cancelled.</summary>
    public bool Deaf { get; set; }
    public List<(TimeSpan? Window, TimeSpan Resolution, TrackFetchPathSet PathSet)> Requests { get; } = [];

    public async Task<ApiResult<TrackPoint[]>> GetServerTrackPointsAsync(DateTimeOffset? from, DateTimeOffset? to, TimeSpan? window,
        TimeSpan resolution, TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
        CancellationToken ct = default)
    {
        Requests.Add((window, resolution, pathSet));
        var points = Answer is null ? Points : Answer(window.GetValueOrDefault(), resolution);
        await Gate.WaitAsync(Deaf ? CancellationToken.None : ct);
        return points is null ? ApiResult<TrackPoint[]>.Fail() : ApiResult<TrackPoint[]>.Ok(points);
    }
}
