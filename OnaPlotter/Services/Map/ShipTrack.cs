using OnaPlotter.Engine;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Signalk;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The ship track: one line of the server's track up to its end and the live
/// trail from there to the boat (<see cref="LiveTrail"/>). The two go on and
/// off together, and the trail is drawn anew whenever the server's part
/// changes.
/// </summary>
/// <param name="server">The server's part.</param>
/// <param name="local">What this device recorded.</param>
/// <param name="frames">Grows the trail by a segment per frame.</param>
/// <param name="ageOf">The age of a time by the server's clock
/// (<see cref="ServerTime.AgeOf"/>).</param>
internal sealed class ShipTrack(
    ServerTrackController server, IMapOverlaysJs overlays, TrackBuffer local, MapFrameBuilder frames,
    TimeProvider time, Func<DateTime, TimeSpan> ageOf)
{
    // The newest recorded point the last tick saw; null while there was none.
    private DateTime? _newestUtc;
    private DateTime _shownUtc;

    private DateTime NowUtc => time.GetUtcNow().UtcDateTime;

    /// <summary>The box of the way sailed since the track was last switched;
    /// null while there is none or the track is hidden.</summary>
    public GeoBounds? Sailed => server.Visible ? LiveTrail.Extent(local.GetSnapshot(), _shownUtc) : null;

    /// <summary>Switches both parts on or off.</summary>
    public Task ToggleAsync(bool visible)
    {
        _shownUtc = NowUtc;
        return LoadAsync(server.ToggleAsync(visible));
    }

    /// <summary>Changes the window the server's part shows.</summary>
    public Task SetDurationAsync(string duration) => LoadAsync(server.SetDurationAsync(duration));

    /// <summary>Changes how fine the server's part is.</summary>
    public Task SetResolutionAsync(string resolution) => LoadAsync(server.SetResolutionAsync(resolution));

    /// <summary>
    /// For every data tick. The trail is drawn anew when its first point is
    /// recorded and after a hole in the recording (a frozen tab, the link or
    /// the GPS down). The server's part is refreshed when due, without
    /// holding up the tick.
    /// </summary>
    public async Task TickAsync()
    {
        var newest = local.Newest?.Timestamp;
        var missed = newest - _newestUtc;
        bool first = newest is not null && _newestUtc is null;
        _newestUtc = newest;
        if (!server.Visible) return;

        bool hole = missed > OwnTrackRecorder.MaxTrailGap;
        if (hole) server.CatchUp(missed!.Value);
        if (first || hole) await DrawTrailAsync();
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (await server.RefreshIfDueAsync()) await DrawTrailAsync();
    }

    // The trail at once for the state the load starts from, and joined to
    // the track it ends with.
    private async Task LoadAsync(Task load)
    {
        await DrawTrailAsync();
        await load;
        await DrawTrailAsync();
    }

    // Lets the next segment continue the trail. A hidden track clears it.
    private Task DrawTrailAsync()
    {
        if (!server.Visible) return overlays.SetColoredTrackAsync([]);

        var now = NowUtc;
        var points = local.GetSnapshot();
        // The recorded points carry this device's time.
        var end = server.DrawnEnd is { } e ? e with { Timestamp = now - ageOf(e.Timestamp) } : null;
        if (points.Length > 0)
            frames.SeedPrevFromTrackTail(end?.Timestamp > points[^1].Timestamp ? end : points[^1], now);
        return overlays.SetColoredTrackAsync(
            LiveTrail.After(points, end, server.MaxJoin, OwnTrackRecorder.MaxTrailGap));
    }
}
