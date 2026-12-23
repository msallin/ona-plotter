namespace OnaPlotter.Services.Bench;

/// <summary>
/// Bake-off scene contract: the four calls that put the identical bench
/// scene (<see cref="BenchScript"/>) on every map engine, so Leaflet,
/// Engine A (<c>GlBench</c>) and MapLibre (<c>ml/mlBench.js</c>) are
/// measured on the same pixels. Implemented by all three engines and
/// exposed through <c>MapSurfaces</c>.
///
/// <para>
/// The plan writes the shape as
/// <c>IBenchApi { SetBearing(double deg); SetIcons(double[] packedLatLonHeadingLabelIdx); SetLabels(string[] labels); SetTrack(double[] lonLat, byte[] bucket); }</c>.
/// The C# methods carry the repo's <c>Task XAsync</c> interop convention
/// (every <c>IMap*Js</c> method has it) because the Leaflet and MapLibre
/// implementations cross JS interop; names and parameters are otherwise
/// the plan's.
/// </para>
///
/// <para>
/// <b>Semantics shared by every implementation:</b>
/// </para>
/// <list type="bullet">
///   <item><description>Each call replaces the whole previous state of
///     what it sets (no deltas): the bench measures the engine's cost of
///     taking a fresh batch, which is what the 1 Hz AIS push does.</description></item>
///   <item><description><see cref="SetLabelsAsync"/> comes before the
///     first <see cref="SetIconsAsync"/>; icons reference labels by
///     index, so strings cross the interop once rather than at 1 Hz.</description></item>
///   <item><description>Angles are degrees, clockwise from true north.
///     Coordinates are WGS84 degrees. Note the two packings use
///     different axis orders: icons are <c>lat, lon</c>, the track is
///     <c>lon, lat</c> (the GeoJSON / GL vertex order).</description></item>
///   <item><description>Implementations do not validate stride or
///     ranges beyond what they need to render; <see cref="BenchScript"/>
///     is the only producer.</description></item>
///   <item><description>The caller may reuse an array once the returned
///     task has completed (the runner refills one icon buffer every
///     second), so an implementation copies whatever it keeps.</description></item>
/// </list>
/// </summary>
public interface IBenchApi
{
    /// <summary>Rotate the map so <paramref name="deg"/> points up
    /// (course-up with that course). 0 = north-up. Values outside
    /// <c>[0, 360)</c> are normalised by the engine. The History page's
    /// Leaflet map is north-up only, so its implementation is a no-op;
    /// the Leaflet rotation baseline runs on <c>/map?bench=loop</c>.</summary>
    Task SetBearingAsync(double deg);

    /// <summary>Replace the icon set. Packed with stride
    /// <see cref="BenchScript.IconStride"/> (4):
    /// <c>[lat, lon, headingDeg, labelIdx, lat, lon, ...]</c>.
    /// <c>headingDeg</c> rotates the icon (true heading, clockwise from
    /// north, in <c>[0, 360)</c>); <c>labelIdx</c> is an integer-valued
    /// index into the array last passed to <see cref="SetLabelsAsync"/>,
    /// drawn as the icon's label (screen-aligned, upright under map
    /// rotation).</summary>
    Task SetIconsAsync(double[] packedLatLonHeadingLabelIdx);

    /// <summary>Replace the label table that
    /// <see cref="SetIconsAsync"/> indexes into.</summary>
    Task SetLabelsAsync(string[] labels);

    /// <summary>Replace the bench track: <paramref name="lonLat"/> packed
    /// <c>[lon, lat, lon, lat, ...]</c> (one pair per point, in order) and
    /// one <paramref name="bucket"/> per point: the speed-bucket index of
    /// <see cref="Utilities.SpeedBuckets"/>, coloured with
    /// <see cref="Utilities.SpeedColor.PaletteFor"/> exactly as the own
    /// track. A segment between points <c>i</c> and <c>i+1</c> takes
    /// point <c>i</c>'s bucket.</summary>
    Task SetTrackAsync(double[] lonLat, byte[] bucket);
}
