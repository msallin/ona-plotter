namespace OnaPlotter.Models;

/// <summary>
/// One sample of own-vessel state at a moment in time. Pushed into
/// <see cref="OnaPlotter.Services.TrackBuffer"/> every few seconds and
/// replayed by the History page (track polyline, scrubbed HUD values).
/// Optional fields are null when the underlying SignalK path was absent
/// at the sampling tick.
///
/// <para>A point of the server's history stands for a stretch of time: its
/// values are means over it. What was highest and lowest in that time is in
/// Extremes, null for a live sample.</para>
///
/// <para>WindDirectionTrue is the compass-from bearing (0..2π, north), not
/// the true wind angle relative to the bow.</para>
/// </summary>
public sealed record TrackPoint(
    DateTime Timestamp,
    double Latitude,
    double Longitude,
    double? SpeedOverGround,
    /// <summary>True north (radians); null without a true or corrected
    /// COG.</summary>
    double? CourseOverGround,
    /// <summary>True north (radians); null without a true or corrected
    /// heading.</summary>
    double? Heading,
    double? WindAngleApparent,
    double? WindSpeedApparent,
    double? WindSpeedTrue,
    double? Depth = null,
    double? WindDirectionTrue = null,
    TrackExtremes? Extremes = null);

/// <summary>The lowest and highest readings behind the means of a
/// <see cref="TrackPoint"/>. A value the server did not tell is null, never
/// made up from the means: they hide the shoal and the gust.</summary>
public sealed record TrackExtremes(
    double? SpeedOverGroundMin = null,
    double? SpeedOverGroundMax = null,
    double? WindSpeedApparentMax = null,
    double? WindSpeedTrueMax = null,
    double? DepthMin = null,
    double? DepthMax = null);
