namespace OnaPlotter.Models;

/// <summary>
/// One sample of own-vessel state at a moment in time. Pushed into
/// <see cref="OnaPlotter.Services.TrackBuffer"/> every few seconds and
/// replayed by the History page (track polyline, scrubbed HUD values).
/// Optional fields are null when the underlying SignalK path was absent
/// at the sampling tick.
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
    double? WindDirectionTrue = null);
