using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Weather;

/// <summary>The currents of a box at a time.</summary>
/// <param name="Box">What was asked for.</param>
/// <param name="TimeUtc">The time they are of.</param>
/// <param name="FetchedUtc">When the server answered.</param>
/// <param name="Currents">At its places. Some may lie outside of it, all when
/// it has none itself (<see cref="CurrentBox.Surroundings"/>).</param>
public sealed record TidalCurrentFrame(CurrentBox Box, DateTime TimeUtc, DateTime FetchedUtc, IReadOnlyList<TidalCurrent> Currents);

/// <summary>
/// The tidal currents of the server, and the last <see cref="Capacity"/> frames
/// of them: the hours the slider passed and the places the chart came from show
/// again without a request, also without a link. One for the app, so they
/// outlive a visit to another page.
/// <para>Not thread safe: its readers share the one WASM thread.</para>
/// <para>For a second source of currents (a surface current of a weather
/// provider): have it make the same frames, and choose between the two
/// here.</para>
/// </summary>
public sealed class TidalCurrentSource
{
    /// <summary>A few hours of a few views, each up to
    /// <see cref="CurrentBox.MostPoints"/> places of 24 bytes.</summary>
    internal const int Capacity = 24;

    private readonly ICurrentsApi _api;
    private readonly ISignalKBaseUrl _server;
    private readonly TimeProvider _time;

    // Least recently used first. So few that a scan is the simplest lookup.
    private readonly List<(string Server, TidalCurrentFrame Frame)> _held = [];

    public TidalCurrentSource(ICurrentsApi api, ISignalKBaseUrl server, TimeProvider time)
    {
        _api = api;
        _server = server;
        _time = time;
    }

    /// <summary>The frame of this server that was asked for or shown last;
    /// null without any.</summary>
    public TidalCurrentFrame? LastUsed => _held.FindLast(h => h.Server == _server.BaseUrl).Frame;

    /// <summary>The newest frame held of <paramref name="timeUtc"/> whose box
    /// serves <paramref name="view"/>, when it is younger than
    /// <paramref name="maxAge"/>. Asks nobody.</summary>
    public TidalCurrentFrame? GetHeld(in ViewSpan view, DateTime timeUtc, TimeSpan maxAge)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        int newest = -1;
        for (int i = 0; i < _held.Count; i++)
        {
            var (server, frame) = _held[i];
            if (frame.TimeUtc != timeUtc || server != _server.BaseUrl || now - frame.FetchedUtc >= maxAge || !frame.Box.Serves(view)) continue;
            if (newest < 0 || frame.FetchedUtc > _held[newest].Frame.FetchedUtc) newest = i;
        }
        if (newest < 0) return null;
        var found = _held[newest];
        _held.RemoveAt(newest);
        _held.Add(found);
        return found.Frame;
    }

    /// <summary>Asks the server for the currents of a box and keeps them, or
    /// those around a small box that has none. The first request that fails is
    /// the answer.</summary>
    public async Task<ApiResult<TidalCurrentFrame>> GetAsync(CurrentBox box, DateTime timeUtc, CancellationToken ct = default)
    {
        string server = _server.BaseUrl;
        var asked = await AskAsync(box, timeUtc, ct);
        if (asked is { Success: true, Value.Count: 0 } && box.Surroundings() is { } around) asked = await AskAsync(around, timeUtc, ct);
        if (!asked.Success) return ApiResult<TidalCurrentFrame>.Fail(asked.Error, asked.StatusCode);
        var frame = new TidalCurrentFrame(box, timeUtc, _time.GetUtcNow().UtcDateTime, asked.Value ?? []);
        _held.RemoveAll(h => h.Server == server && h.Frame.TimeUtc == timeUtc && h.Frame.Box == box);
        if (_held.Count == Capacity) _held.RemoveAt(0);
        _held.Add((server, frame));
        return ApiResult<TidalCurrentFrame>.Ok(frame);
    }

    private async Task<ApiResult<IReadOnlyList<TidalCurrent>>> AskAsync(CurrentBox box, DateTime timeUtc, CancellationToken ct)
    {
        var parts = box.Parts();
        IReadOnlyList<TidalCurrent> currents = [];
        foreach (var (area, maxPoints) in parts)
        {
            var result = await _api.GetGridAsync(area, timeUtc, maxPoints, ct);
            if (!result.Success) return result;
            var points = result.Value ?? [];
            // What lies just outside of a part over the antimeridian is in the other one.
            currents = parts.Count == 1 ? points : [.. currents, .. points.Where(p => p.Lon >= area.West && p.Lon <= area.East)];
        }
        return ApiResult<IReadOnlyList<TidalCurrent>>.Ok(currents);
    }
}
