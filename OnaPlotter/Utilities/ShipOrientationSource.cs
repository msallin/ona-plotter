using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Helm-picked source for the chart boat-icon rotation. Distinct
/// from the <c>PreferMagneticHeading</c> / <c>PreferMagneticCourse</c>
/// switches which decide which variant the HDG / COG numeric
/// readouts pick: this setting picks the FIELD that drives the
/// graphical boat-icon arrow.
///
/// <para>Default <see cref="HeadingTrue"/>: marine charts are
/// north-true and digital compasses with a true-heading output are
/// the most accurate live source. Boats without a heading sensor
/// fall back through the chain in <see cref="ShipOrientationResolver.ResolveTrue"/>.
/// A magnetic pick picks the sensor, not the reference: the icon is
/// always drawn against true north.</para>
/// </summary>
public enum ShipOrientationSource
{
    HeadingTrue,
    HeadingMagnetic,
    CogTrue,
    CogMagnetic,
}

/// <summary>
/// Stringly-typed setting <-> enum + a resolver that picks the
/// orientation angle from <see cref="NavigationData"/> with a
/// deterministic fallback chain.
///
/// <para>The fallback chain prefers the helm's pick first, then
/// the same KIND with the other variant (true vs magnetic), then
/// the other kind in the helm-picked variant, then the last
/// remaining field. Boats that publish only one field still get a
/// rotating boat icon; the chip stays glanceable instead of
/// vanishing because the helm picked a field this server doesn't
/// publish.</para>
/// </summary>
public static class ShipOrientationResolver
{
    /// <summary>Persisted-string default (<c>"headingTrue"</c>).
    /// Mirrored on <see cref="OnaPlotter.Services.Settings.IMapDisplaySettings.ShipOrientationSource"/>'s
    /// initial value.</summary>
    public const string DefaultSetting = "headingTrue";

    /// <summary>Persisted-string &lt;-&gt; enum mapping. Unknown
    /// strings fall back to <see cref="ShipOrientationSource.HeadingTrue"/>
    /// rather than throw - a corrupt localStorage value should
    /// never crash the chart.</summary>
    public static ShipOrientationSource Parse(string? raw) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "headingmagnetic" or "headingmag" or "hdgmag" => ShipOrientationSource.HeadingMagnetic,
            "cogtrue" => ShipOrientationSource.CogTrue,
            "cogmagnetic" or "cogmag" => ShipOrientationSource.CogMagnetic,
            _ => ShipOrientationSource.HeadingTrue,
        };

    /// <summary>Round-trip the enum to its persisted-string form.</summary>
    public static string ToSetting(ShipOrientationSource s) => s switch
    {
        ShipOrientationSource.HeadingMagnetic => "headingMagnetic",
        ShipOrientationSource.CogTrue => "cogTrue",
        ShipOrientationSource.CogMagnetic => "cogMagnetic",
        _ => "headingTrue",
    };

    /// <summary>
    /// The boat-icon angle in radians from TRUE north: the chart is true
    /// north, so a magnetic field is turned to true with the published
    /// variation (<see cref="NavigationData.MagneticToTrue"/>) and skipped
    /// without one. The helm's pick goes first, then the fallback chain.
    /// A picked COG variant reads its 30 s mean when there is one, so the
    /// icon stops twitching with every wave; a COG reached as a fallback
    /// reads the live value, so a boat without a heading sensor sees its
    /// icon follow a turn at once.
    /// <code>
    /// pick HeadingTrue, headingMagnetic 100°, variation +10° -> 110°
    /// pick HeadingTrue, headingMagnetic 100°, no variation,
    ///                   courseOverGroundTrue 95°             -> 95°
    /// </code>
    /// </summary>
    /// <param name="source">Helm-picked source.</param>
    /// <param name="data">Live navigation snapshot.</param>
    /// <param name="smoothedCogTrue">30 s mean of the true COG, or null;
    /// read only when <paramref name="source"/> is
    /// <see cref="ShipOrientationSource.CogTrue"/>.</param>
    /// <param name="smoothedCogMagnetic">30 s mean of the magnetic COG, or
    /// null; read only when <paramref name="source"/> is
    /// <see cref="ShipOrientationSource.CogMagnetic"/>.</param>
    /// <returns>The true angle, or null when no field resolves to true
    /// north.</returns>
    public static double? ResolveTrue(
        ShipOrientationSource source,
        NavigationData data,
        double? smoothedCogTrue = null,
        double? smoothedCogMagnetic = null)
    {
        double? Pick(ShipOrientationSource s) => s switch
        {
            ShipOrientationSource.HeadingTrue => data.HeadingTrue,
            ShipOrientationSource.HeadingMagnetic => ToTrue(data, data.HeadingMagnetic),
            ShipOrientationSource.CogTrue =>
                (s == source ? smoothedCogTrue : null) ?? data.CourseOverGroundTrue,
            ShipOrientationSource.CogMagnetic =>
                ToTrue(data, (s == source ? smoothedCogMagnetic : null) ?? data.CourseOverGroundMagnetic),
            _ => throw new ArgumentOutOfRangeException(nameof(s), s, null),
        };

        foreach (var step in FallbackChain(source))
        {
            if (Pick(step) is double v) return v;
        }
        return null;
    }

    private static double? ToTrue(NavigationData data, double? magnetic) =>
        magnetic is double m ? data.MagneticToTrue(m) : null;

    /// <summary>Pick order: helm choice -> other variant of same
    /// kind -> other kind in the picked variant -> last field.
    /// Encodes the helm's preference (kind > variant > kind +
    /// variant) without burying it in if/else.</summary>
    private static ShipOrientationSource[] FallbackChain(ShipOrientationSource pick) =>
        (int)pick is >= 0 and < 4 ? Chains[(int)pick] : Chains[0];

    // Indexed by ShipOrientationSource; built once, so resolving the icon
    // every frame allocates nothing. A new enum value needs a row here.
    private static readonly ShipOrientationSource[][] Chains =
    [
        [ShipOrientationSource.HeadingTrue, ShipOrientationSource.HeadingMagnetic,
         ShipOrientationSource.CogTrue, ShipOrientationSource.CogMagnetic],
        [ShipOrientationSource.HeadingMagnetic, ShipOrientationSource.HeadingTrue,
         ShipOrientationSource.CogMagnetic, ShipOrientationSource.CogTrue],
        [ShipOrientationSource.CogTrue, ShipOrientationSource.CogMagnetic,
         ShipOrientationSource.HeadingTrue, ShipOrientationSource.HeadingMagnetic],
        [ShipOrientationSource.CogMagnetic, ShipOrientationSource.CogTrue,
         ShipOrientationSource.HeadingMagnetic, ShipOrientationSource.HeadingTrue],
    ];
}
