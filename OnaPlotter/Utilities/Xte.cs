namespace OnaPlotter.Utilities;

/// <summary>
/// How far off the leg the boat is, as a band: it colours the cross-track
/// readout (<see cref="Format.XteClass"/>).
/// </summary>
public static class Xte
{
    /// <summary>Below this absolute XTE (metres) the boat is "on the line".</summary>
    public const double OnLineThresholdMeters = 50.0;

    /// <summary>Below this absolute XTE (metres) the boat is "drifting".
    /// Above it the boat is "off course".</summary>
    public const double OffCourseThresholdMeters = 200.0;

    /// <summary>
    /// XTE severity. Maps onto the same ok / warn / danger palette used
    /// by the alarm severity tokens.
    /// </summary>
    public enum Severity { OnLine, Drifting, OffCourse }

    /// <summary>
    /// Classifies a signed cross-track error into a severity band. The bands
    /// are the same on both sides of the leg.
    /// </summary>
    /// <param name="xteMeters">The error in metres, finite.</param>
    public static Severity Classify(double xteMeters)
    {
        double abs = System.Math.Abs(xteMeters);
        if (abs < OnLineThresholdMeters) return Severity.OnLine;
        if (abs < OffCourseThresholdMeters) return Severity.Drifting;
        return Severity.OffCourse;
    }
}
