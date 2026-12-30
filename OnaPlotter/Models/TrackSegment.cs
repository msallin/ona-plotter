namespace OnaPlotter.Models;

/// <summary>
/// A stay or a trip: a stretch of a track in which the boat was at rest or
/// under way (<see cref="Services.TrackSegmenter"/>). SI units;
/// <see cref="Utilities.Unit"/> converts for the screen.
/// <para>
/// A trip starts at the last sample of the stay before it and ends at the
/// first of the stay after it, so those two are in both. Averages and extremes
/// are without them.
/// </para>
/// <para>
/// An average is over the samples that have the value, null without any. A max
/// or min comes from <see cref="TrackPoint.Extremes"/>, and is null where the
/// server did not tell them.
/// </para>
/// </summary>
/// <param name="StartUtc">Time of the first sample.</param>
/// <param name="EndUtc">Time of the last sample.</param>
/// <param name="StartLat">Latitude of the first sample (deg).</param>
/// <param name="StartLon">Longitude of the first sample (deg).</param>
/// <param name="EndLat">Latitude of the last sample (deg).</param>
/// <param name="EndLon">Longitude of the last sample (deg).</param>
/// <param name="DistanceMetres">The way from sample to sample. For a stay it is
/// the jitter of the GPS, up to tens of metres.</param>
/// <param name="SogAvgMs">Mean SOG.</param>
/// <param name="SogMaxMs">Highest SOG.</param>
/// <param name="SogMinMs">Lowest SOG.</param>
/// <param name="WindSpeedAvgMs">Mean true wind speed.</param>
/// <param name="IsStationary">A stay, at anchor, at the berth or
/// adrift.</param>
/// <param name="FirstPoint">Index of the first sample in the track that was
/// segmented.</param>
/// <param name="PointCount">Number of samples, two or more.</param>
/// <param name="DepthAvgM">Mean depth below the transducer.</param>
/// <param name="DepthMaxM">Greatest depth.</param>
/// <param name="DepthMinM">Least depth.</param>
/// <param name="WindSpeedTrueMaxMs">Highest true wind speed.</param>
/// <param name="WindSpeedApparentAvgMs">Mean apparent wind speed.</param>
/// <param name="WindSpeedApparentMaxMs">Highest apparent wind speed.</param>
/// <param name="WindDirectionTrueAvgRad">Circular mean of the direction the
/// true wind came from (rad, 0 to 2π).</param>
public sealed record TrackSegment(
    DateTime StartUtc,
    DateTime EndUtc,
    double StartLat,
    double StartLon,
    double EndLat,
    double EndLon,
    double DistanceMetres,
    double? SogAvgMs,
    double? SogMaxMs,
    double? SogMinMs,
    double? WindSpeedAvgMs,
    bool IsStationary,
    int FirstPoint,
    int PointCount,
    double? DepthAvgM = null,
    double? DepthMaxM = null,
    double? DepthMinM = null,
    double? WindSpeedTrueMaxMs = null,
    double? WindSpeedApparentAvgMs = null,
    double? WindSpeedApparentMaxMs = null,
    double? WindDirectionTrueAvgRad = null)
{
    public TimeSpan Duration => EndUtc - StartUtc;

    /// <summary>The samples of the segment in <paramref name="track"/>, the one
    /// it was made of.</summary>
    public ArraySegment<TrackPoint> PointsIn(TrackPoint[] track) => new(track, FirstPoint, PointCount);
}
