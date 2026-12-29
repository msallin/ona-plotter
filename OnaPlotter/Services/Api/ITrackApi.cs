using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>
/// Fetches the server-stored historical track for own vessel from the
/// SignalK History API v2 (<c>/signalk/v2/api/history/values</c>).
/// A window without a track is a success without points; a server that did
/// not answer, refused (501 without a history provider) or sent something
/// else is a failure.
/// </summary>
public interface ITrackApi
{
    /// <summary>
    /// Rich fetch including timestamps + SOG + (when the server has
    /// the path) wind. Used by the History page for segmentation
    /// (stationary vs moving) and per-segment stats. Either pass
    /// <paramref name="from"/> + <paramref name="to"/> for an absolute
    /// window, or pass <paramref name="window"/> for one that ends now by
    /// the server's clock.
    /// <para>
    /// Multi-path query: the API returns time-aligned samples for
    /// every requested path in a single round-trip. Paths whose
    /// values are absent for a given tick come back as null at that
    /// row index; the parser keeps the position fix and drops just
    /// the missing field, so a sporadic SOG feed doesn't punch holes
    /// in the track polyline.
    /// </para>
    /// </summary>
    /// <param name="from">Inclusive start of the window. Pass null
    /// alongside null <paramref name="to"/> to fall back to
    /// <paramref name="window"/>.</param>
    /// <param name="to">Exclusive end of the window. When null with
    /// non-null <paramref name="from"/>, defaults to "now".</param>
    /// <param name="window">Length of the window, a day when null.
    /// Ignored when <paramref name="from"/> is supplied.</param>
    /// <param name="resolution">The time each point stands for, in whole
    /// seconds.</param>
    Task<ApiResult<TrackPoint[]>> GetServerTrackPointsAsync(
        DateTimeOffset? from,
        DateTimeOffset? to,
        TimeSpan? window,
        TimeSpan resolution,
        TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
        CancellationToken ct = default);
}

/// <summary>Which SignalK paths the history fetch should request.
/// The server returns one column per requested path; everything that
/// isn't asked for stays off the wire AND off the parser. Pick
/// whichever variant covers what the caller actually consumes.</summary>
public enum TrackFetchPathSet
{
    /// <summary>Position + SOG only. Used by the Map's server-track
    /// overlay (<c>ServerTrackController</c>) where the chart
    /// colours each segment by speed bucket. Cuts the request payload
    /// + the server response by ~4 columns per row on a busy harbour
    /// fetch and stops the parser from materialising fields the caller
    /// discards.</summary>
    MapTrack,
    /// <summary>Position, SOG, COG, heading, true and apparent wind speed,
    /// true wind direction and depth below the transducer, with the lowest
    /// and highest SOG and depth and the highest wind speeds
    /// (<see cref="TrackPoint.Extremes"/>). Used by the History page
    /// (segmenter, trip detail panel).
    /// Default so an unsuspecting new caller gets the full shape
    /// rather than a half-populated <see cref="TrackPoint"/>.</summary>
    Rich,
    /// <summary>Position, SOG and the wind speeds, each of these as mean
    /// and maximum. Used by the Stats page, whose windows are up to a year
    /// long.</summary>
    Stats,
    /// <summary>Position + apparent wind angle + apparent wind speed +
    /// true wind direction + true wind speed. Used by the WindRose
    /// page to pre-warm <see cref="OnaPlotter.Services.INavigationAverages"/>
    /// at page mount so the helm sees the recent shift trend + the
    /// gust/lull/mean chips immediately instead of after a 5-min
    /// stare. Position is along for the ride because the parser
    /// rejects rows without a fix.</summary>
    WindSeed,
}
