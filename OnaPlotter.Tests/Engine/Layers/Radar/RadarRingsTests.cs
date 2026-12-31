using System.Runtime.InteropServices;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Radar;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Layers.Radar;

/// <summary><see cref="RadarRings"/>: where the rings lie, how they are
/// drawn and when they are written again.</summary>
public class RadarRingsTests
{
    private const double Lat = 54.3233, Lon = 10.1394, Range = 1852;
    // Px a world unit at zoom 14.
    private const double Scale = 256 * 16384;
    private static readonly Rgba Color = new(200, 100, 50, 255);

    [Test]
    public async Task Written_Again_Only_For_A_Move_That_Shows_On_Screen()
    {
        var rings = new RadarRings();
        await Assert.That(rings.Update(4, Range, Lat, Lon, Color, Scale, moved: true)).IsTrue();
        var written = rings.Records.ToArray();

        // A metre north grows the outer ring by far less than a pixel.
        await Assert.That(rings.Update(4, Range, Lat + 1e-5, Lon, Color, Scale, moved: true)).IsFalse();
        await Assert.That(rings.Records.SequenceEqual(written)).IsTrue();

        // A degree north stretches it by several.
        await Assert.That(rings.Update(4, Range, Lat + 1, Lon, Color, Scale, moved: true)).IsTrue();
        await Assert.That(rings.Records.SequenceEqual(written)).IsFalse();
    }

    [Test]
    // By the Mercator edge the ring's north is cut off: going on, its height
    // changes and its width hardly; past the edge only its width does.
    [Arguments(85.045, 85.047, 2e4)]
    [Arguments(88.0, 88.5, Scale)]
    public async Task Either_Radius_Changing_Alone_Has_Them_Written_Again(double from, double to, double scale)
    {
        var rings = new RadarRings();
        rings.Update(1, Range, from, Lon, Color, scale, moved: true);

        await Assert.That(rings.Update(1, Range, to, Lon, Color, scale, moved: true)).IsTrue();
    }

    [Test]
    public async Task Each_Ring_Is_Closed_Its_Dashes_Run_On_And_The_Outer_One_Is_Solid()
    {
        var rings = new RadarRings();
        rings.Update(3, Range, Lat, Lon, Color, Scale, moved: true);
        var records = rings.Records.ToArray();
        await Assert.That(records.Length).IsEqualTo(3 * RadarRings.Segments * LineRecord.Floats);

        for (int ring = 0; ring < 3; ring++)
        {
            bool outer = ring == 2;
            var segments = records.Chunk(LineRecord.Floats).Skip(ring * RadarRings.Segments).Take(RadarRings.Segments).ToArray();
            double along = 0;
            for (int s = 0; s < segments.Length; s++)
            {
                var r = segments[s];
                var next = segments[(s + 1) % segments.Length];
                if ((r[LineRecord.X1], r[LineRecord.Y1]) != (next[LineRecord.X0], next[LineRecord.Y0]))
                    throw new InvalidOperationException($"ring {ring} is open after segment {s}");
                if (Math.Abs(r[LineRecord.Length] - along) > 1e-9)
                    throw new InvalidOperationException($"ring {ring} segment {s} starts its dashes at {r[LineRecord.Length]}, not {along}");
                along += double.Hypot(r[LineRecord.X1] - r[LineRecord.X0], r[LineRecord.Y1] - r[LineRecord.Y0]);
                await Assert.That((r[LineRecord.Width], r[LineRecord.Dash], r[LineRecord.Gap],
                    MemoryMarshal.Cast<float, int>(r.AsSpan())[LineRecord.Color]))
                    .IsEqualTo(outer
                        ? (RadarRings.ActiveWidthPx, 0f, 0f, Color.WithOpacity(RadarRings.ActiveOpacity).Packed)
                        : (RadarRings.InnerWidthPx, RadarRings.InnerDashPx, RadarRings.InnerGapPx,
                            Color.WithOpacity(RadarRings.InnerOpacity).Packed));
            }
        }
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(54.0)]
    [Arguments(-70.0)]
    public async Task The_East_Point_Is_The_Range_Away_Over_The_Sphere(double lat)
    {
        const double range = 48 * 1852;
        var rings = new RadarRings();
        rings.Update(1, range, lat, Lon, Color, Scale, moved: true);

        // A quarter of the way round from north.
        var east = rings.Records.Slice(RadarRings.Segments / 4 * LineRecord.Floats, LineRecord.Floats);
        var centre = Projection.ToWorld(lat, Lon);
        var (lat2, lon2) = Projection.ToLatLon(new WorldPoint(centre.X + east[LineRecord.X0], centre.Y + east[LineRecord.Y0]));
        double a = lat * GeoMath.DegToRad, b = lat2 * GeoMath.DegToRad;
        double degrees = Math.Acos(Math.Sin(a) * Math.Sin(b) + Math.Cos(a) * Math.Cos(b) * Math.Cos((lon2 - Lon) * GeoMath.DegToRad))
            * GeoMath.RadToDeg;

        await Assert.That(degrees * GeoMath.MetersPerDegree).IsEqualTo(range).Within(1);
    }

    [Test]
    public async Task A_Ring_Too_Small_For_The_Sphere_Formula_Is_Still_Round()
    {
        var rings = new RadarRings();
        rings.Update(1, 1e-4, Lat, Lon, Color, Scale, moved: true);

        var east = rings.Records.Slice(RadarRings.Segments / 4 * LineRecord.Floats, LineRecord.Floats);
        double north = -rings.TopOffset(0);
        await Assert.That(east[LineRecord.X0] / north).IsEqualTo(1).Within(0.01);
    }
}
