namespace OnaPlotter.Utilities;

/// <summary>
/// The headings of the two tacks at one wind angle: on starboard tack the
/// wind is on the starboard side, so the boat heads left of the wind. Wind
/// from north at 45 degrees: starboard tack heads 315, port tack 045.
/// Neither is brought into one turn.
/// </summary>
public readonly record struct TackHeadings(double Starboard, double Port)
{
    /// <summary>From the direction the wind comes from and the wind angle,
    /// whose sign does not matter; the headings are in their unit.</summary>
    public static TackHeadings From(double twd, double twa)
    {
        double angle = Math.Abs(twa);
        return new(twd - angle, twd + angle);
    }
}
