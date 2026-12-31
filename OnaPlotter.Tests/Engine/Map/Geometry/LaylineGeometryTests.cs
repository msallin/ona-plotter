using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Map.Geometry;

/// <summary>
/// <see cref="LaylineGeometry"/>'s behaviours, with endpoints computed
/// outside it:
/// <list type="number">
/// <item>starboard tack bears TWD - |TWA|, port tack TWD + |TWA|;</item>
/// <item>every line is 5 nm, straight between its start and the
/// great-circle destination;</item>
/// <item>the waypoint pair starts at the waypoint on the reciprocal
/// bearings;</item>
/// <item>the waypoint pair exists only with both waypoint coordinates and
/// is removed when they go;</item>
/// <item>the boat pair is redrawn only when the boat or the bearings
/// change, the waypoint pair only when the waypoint or the bearings
/// change;</item>
/// <item><c>Clear</c> removes everything and forgets the inputs, so the next
/// call draws all.</item>
/// </list>
/// The |TWA| is taken upstream (<see cref="MapFrameBuilder"/>), so a
/// negative TWA is rejected rather than folded.
/// </summary>
public class LaylineGeometryTests
{
    private static readonly GeoPosition Boat = new(54.32, 10.14);
    private static readonly FrameLaylines WithWaypoint = new(54.32, 10.14, 0.3, 0.75, 54.45, 10.30);
    private static readonly FrameLaylines NoWaypoint = WithWaypoint with { WpLat = null, WpLon = null };

    private static async Task AssertWorld(WorldPoint actual, double lat, double lon)
    {
        var expected = Projection.ToWorld(lat, lon);
        await Assert.That(actual.X).IsEqualTo(expected.X).Within(1e-12);
        await Assert.That(actual.Y).IsEqualTo(expected.Y).Within(1e-12);
    }

    private static async Task AssertBearingAndLength(WorldSegment line, double bearingDeg)
    {
        var (lat1, lon1) = Projection.ToLatLon(line.Start);
        var (lat2, lon2) = Projection.ToLatLon(line.End);
        await Assert.That(GeoMath.HaversineMeters(lat1, lon1, lat2, lon2)).IsEqualTo(5 * 1852.0).Within(1e-6);
        double off = GeoMath.BearingDeg(lat1, lon1, lat2, lon2) - bearingDeg;
        await Assert.That(Math.Abs((off % 360 + 540) % 360 - 180)).IsLessThan(1e-6);
    }

    [Test]
    public async Task Endpoints_LieFiveMilesOut()
    {
        // Great-circle points from the boat on 0.3 -/+ 0.75 rad and from the
        // waypoint on those + pi, all 5 nm.
        var l = new LaylineGeometry();
        await Assert.That(l.Update(Boat, WithWaypoint)).IsEqualTo(LaylineChanges.Boat | LaylineChanges.Waypoint);
        await Assert.That(l.IsDrawn).IsTrue();
        await Assert.That(l.HasWaypointLines).IsTrue();
        await Assert.That(l.BoatStarboard.Start).IsEqualTo(Boat.World);
        await Assert.That(l.BoatPort.Start).IsEqualTo(Boat.World);
        await AssertWorld(l.BoatStarboard.End, 54.39497071569643, 10.077782463230644);
        await AssertWorld(l.BoatPort.End, 54.36137282147399, 10.263974920248815);
        await AssertWorld(l.WaypointStarboard.Start, 54.45, 10.30);
        await AssertWorld(l.WaypointPort.Start, 54.45, 10.30);
        await AssertWorld(l.WaypointStarboard.End, 54.37499731536482, 10.362187265830903);
        await AssertWorld(l.WaypointPort.End, 54.40850003897418, 10.175882643169686);
    }

    [Test]
    public async Task WindFromNorth_Twa45_StarboardHeads315_PortHeads045_Waypoint135And225()
    {
        // A worked example.
        var l = new LaylineGeometry();
        l.Update(Boat, new FrameLaylines(Boat.Lat, Boat.Lon, 0, Math.PI / 4, 54.45, 10.30));
        await AssertBearingAndLength(l.BoatStarboard, 315);
        await AssertBearingAndLength(l.BoatPort, 45);
        await AssertBearingAndLength(l.WaypointStarboard, 135);
        await AssertBearingAndLength(l.WaypointPort, 225);
    }

    [Test]
    public async Task NoWaypoint_DrawsOnlyTheBoatPair_AndALostWaypointRemovesItsPair()
    {
        var l = new LaylineGeometry();
        await Assert.That(l.Update(Boat, NoWaypoint)).IsEqualTo(LaylineChanges.Boat);
        await Assert.That(l.HasWaypointLines).IsFalse();
        await Assert.That(l.Update(Boat, WithWaypoint)).IsEqualTo(LaylineChanges.Waypoint);
        await Assert.That(l.Update(Boat, NoWaypoint)).IsEqualTo(LaylineChanges.Waypoint);
        await Assert.That(l.HasWaypointLines).IsFalse();
        await Assert.That(l.Update(Boat, NoWaypoint)).IsEqualTo(LaylineChanges.None);
    }

    [Test]
    public async Task EachPair_IsRedrawnOnlyForItsOwnInputs()
    {
        var l = new LaylineGeometry();
        l.Update(Boat, WithWaypoint);
        await Assert.That(l.Update(Boat, WithWaypoint)).IsEqualTo(LaylineChanges.None);
        // The boat sails on: only its pair follows.
        var moved = new GeoPosition(54.33, 10.15);
        var waypointPair = (l.WaypointStarboard, l.WaypointPort);
        await Assert.That(l.Update(moved, WithWaypoint with { Lat = 54.33, Lon = 10.15 })).IsEqualTo(LaylineChanges.Boat);
        await Assert.That((l.WaypointStarboard, l.WaypointPort)).IsEqualTo(waypointPair);
        // A wind shift turns both pairs.
        await Assert.That(l.Update(moved, WithWaypoint with { Lat = 54.33, Lon = 10.15, TwdRad = 0.35 }))
            .IsEqualTo(LaylineChanges.Boat | LaylineChanges.Waypoint);
        // A leg advance moves only the waypoint pair.
        await Assert.That(l.Update(moved, WithWaypoint with { Lat = 54.33, Lon = 10.15, TwdRad = 0.35, WpLat = 54.5 }))
            .IsEqualTo(LaylineChanges.Waypoint);
    }

    [Test]
    public async Task Clear_RemovesEverything_AndTheNextUpdateDrawsAll()
    {
        var l = new LaylineGeometry();
        l.Update(Boat, WithWaypoint);
        l.Clear();
        await Assert.That(l.IsDrawn).IsFalse();
        await Assert.That(l.HasWaypointLines).IsFalse();
        await Assert.That(l.Update(Boat, WithWaypoint)).IsEqualTo(LaylineChanges.Boat | LaylineChanges.Waypoint);
    }

    [Test]
    public async Task WaypointAcrossTheAntimeridian_IsDrawnNextToTheBoat()
    {
        var boat = new GeoPosition(-17.0, 179.9);
        var l = new LaylineGeometry();
        l.Update(boat, new FrameLaylines(-17.0, 179.9, 0, Math.PI / 4, -16.9, -179.9));
        await Assert.That(l.WaypointStarboard.Start.X - boat.World.X).IsEqualTo(0.2 / 360).Within(1e-12);
        await Assert.That(Math.Abs(l.WaypointPort.End.X - boat.World.X)).IsLessThan(1e-3);
        // The boat crossing the line moves the unchanged waypoint pair by
        // a world.
        double before = l.WaypointStarboard.Start.X;
        var crossed = new GeoPosition(-17.0, -179.95);
        await Assert.That(l.Update(crossed, new FrameLaylines(-17.0, -179.95, 0, Math.PI / 4, -16.9, -179.9)))
            .IsEqualTo(LaylineChanges.Boat | LaylineChanges.Waypoint);
        await Assert.That(before - l.WaypointStarboard.Start.X).IsEqualTo(1.0).Within(1e-12);
    }

    [Test]
    public async Task InvalidRecords_Throw_AndChangeNothing()
    {
        var l = new LaylineGeometry();
        await Assert.That(() => l.Update(Boat, WithWaypoint with { Lat = 54.0 })).ThrowsExactly<ArgumentException>();
        await Assert.That(() => l.Update(Boat, WithWaypoint with { WpLon = null })).ThrowsExactly<ArgumentException>();
        await Assert.That(() => l.Update(Boat, WithWaypoint with { TwaRad = -0.1 })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => l.Update(Boat, WithWaypoint with { TwdRad = double.NaN })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => l.Update(Boat, WithWaypoint with { TwaRad = double.PositiveInfinity })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => l.Update(Boat, WithWaypoint with { WpLat = double.NaN })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => l.Update(Boat, WithWaypoint with { WpLon = double.NegativeInfinity })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(l.IsDrawn).IsFalse();
    }

    [Test]
    [Arguments(double.NaN, 10.30)]
    [Arguments(54.45, double.NaN)]
    public async Task A_Bad_Waypoint_Leaves_The_Lines_Where_They_Were(double wpLat, double wpLon)
    {
        var l = new LaylineGeometry();
        l.Update(Boat, WithWaypoint);
        var drawn = l.BoatStarboard;
        var moved = new GeoPosition(54.33, 10.14);
        await Assert.That(() => l.Update(moved, new FrameLaylines(54.33, 10.14, 0.3, 0.75, wpLat, wpLon)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(l.BoatStarboard).IsEqualTo(drawn);
    }

    [Test]
    public async Task With_No_Tacking_Angle_Both_Laylines_Head_Into_The_Wind()
    {
        var l = new LaylineGeometry();
        l.Update(Boat, new FrameLaylines(Boat.Lat, Boat.Lon, 0, 0, null, null));
        await AssertBearingAndLength(l.BoatStarboard, 0);
        await AssertBearingAndLength(l.BoatPort, 0);
    }

    [Test]
    public async Task Property_MatchesTheReferenceLaylines()
    {
        // Random sailing, wind shifts, waypoints coming and going and the
        // odd clear, against an independent reference. Away from
        // the antimeridian, which has its own test above.
        var rng = new Random(0x1A71);
        for (int round = 0; round < 50; round++)
        {
            var l = new LaylineGeometry();
            var reference = new ReferenceLaylines();
            double lat = rng.NextDouble() * 120 - 60, lon = rng.NextDouble() * 300 - 150;
            double twd = rng.NextDouble() * 2 * Math.PI, twa = rng.NextDouble() * 1.2;
            double? wpLat = null, wpLon = null;
            for (int step = 0; step < 60; step++)
            {
                switch (rng.Next(8))
                {
                    case 0: case 1: case 2: lat += 1e-3 * rng.NextDouble(); lon += 1e-3 * rng.NextDouble(); break;
                    case 3: twd += 0.05 * (rng.NextDouble() - 0.5); break;
                    case 4: twa = rng.NextDouble() * 1.2; break;
                    case 5 when wpLat is null:
                        wpLat = lat + 0.1 * rng.NextDouble();
                        wpLon = lon + 0.1 * rng.NextDouble();
                        break;
                    case 5:
                        wpLat = wpLon = null;
                        break;
                    case 6:
                        if (rng.Next(4) == 0) { l.Clear(); reference.Clear(); }
                        break;
                    default: break; // the same frame again
                }
                var boat = new GeoPosition(lat, lon);
                var changes = l.Update(boat, new FrameLaylines(lat, lon, twd, twa, wpLat, wpLon));
                var (boatDrawn, wpChanged) = reference.SetLaylines(lat, lon, twd, twa, wpLat, wpLon);
                var expected = (boatDrawn ? LaylineChanges.Boat : LaylineChanges.None)
                    | (wpChanged ? LaylineChanges.Waypoint : LaylineChanges.None);
                await Assert.That(changes).IsEqualTo(expected);
                await AssertWorld(l.BoatStarboard.End, reference.Starboard.Lat, reference.Starboard.Lon);
                await AssertWorld(l.BoatPort.End, reference.Port.Lat, reference.Port.Lon);
                await Assert.That(l.HasWaypointLines).IsEqualTo(reference.HasWaypointLines);
                if (!reference.HasWaypointLines) continue;
                await AssertWorld(l.WaypointStarboard.Start, wpLat!.Value, wpLon!.Value);
                await AssertWorld(l.WaypointStarboard.End, reference.WpStarboard.Lat, reference.WpStarboard.Lon);
                await AssertWorld(l.WaypointPort.End, reference.WpPort.Lat, reference.WpPort.Lon);
            }
        }
    }

    // The reference: the inputs last drawn are kept as tuples, and each
    // call reports whether it drew the boat pair and whether it drew or
    // removed the waypoint pair.
    private sealed class ReferenceLaylines
    {
        private (double, double, double, double)? _boatKey;
        private (double, double, double, double)? _wpKey;

        public (double Lat, double Lon) Starboard, Port, WpStarboard, WpPort;
        public bool HasWaypointLines;

        public (bool Boat, bool Waypoint) SetLaylines(double selfLat, double selfLon, double twdRad, double twaRad,
            double? wpLat, double? wpLon)
        {
            const double lineLen = 5 * 1852;
            double absTwa = Math.Abs(twaRad);
            double stbdBrg = twdRad - absTwa, portBrg = twdRad + absTwa;
            bool boat = false, waypoint = false;
            var boatKey = (selfLat, selfLon, stbdBrg, portBrg);
            if (boatKey != _boatKey)
            {
                _boatKey = boatKey;
                Starboard = GeoMath.DestPoint(selfLat, selfLon, stbdBrg, lineLen);
                Port = GeoMath.DestPoint(selfLat, selfLon, portBrg, lineLen);
                boat = true;
            }
            if (wpLat is double la && wpLon is double lo)
            {
                var wpKey = (la, lo, stbdBrg, portBrg);
                if (wpKey != _wpKey || !HasWaypointLines)
                {
                    _wpKey = wpKey;
                    WpStarboard = GeoMath.DestPoint(la, lo, stbdBrg + Math.PI, lineLen);
                    WpPort = GeoMath.DestPoint(la, lo, portBrg + Math.PI, lineLen);
                    HasWaypointLines = true;
                    waypoint = true;
                }
            }
            else
            {
                _wpKey = null;
                waypoint = HasWaypointLines;
                HasWaypointLines = false;
            }
            return (boat, waypoint);
        }

        public void Clear()
        {
            _boatKey = null;
            _wpKey = null;
            HasWaypointLines = false;
        }
    }
}
