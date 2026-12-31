using OnaPlotter.Engine.Layers.Routes;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Editing;

namespace OnaPlotter.Tests.Engine.Layers.Routes;

/// <summary>
/// <see cref="WorldLine"/>: what counts as other points, which copy of the
/// world a line is drawn in, and how near a pointer has to be to be worth
/// testing against it.
/// </summary>
public class WorldLineTests
{
    private const double Width = 1024, Height = 768;

    private static MapCamera Camera(double lat, double lon, double zoom = 4, int world = 0)
    {
        var camera = new MapCamera(Width, Height);
        var centre = Projection.ToWorld(lat, lon);
        camera.JumpTo(new WorldPoint(centre.X + world, centre.Y), zoom);
        return camera;
    }

    private static WorldLine Line(params double[][] points)
    {
        var line = new WorldLine();
        line.Set(points);
        return line;
    }

    [Test]
    public async Task A_Point_Moved_In_Latitude_Or_Longitude_Alone_Is_A_New_Line()
    {
        var line = Line([60, 24], [61, 25]);

        await Assert.That(line.Set([[60, 24], [61, 25]])).IsEqualTo(WorldLineResult.Unchanged);
        await Assert.That(line.Set([[60.5, 24], [61, 25]])).IsEqualTo(WorldLineResult.Changed);
        await Assert.That(line.Set([[60.5, 24], [61, 25.5]])).IsEqualTo(WorldLineResult.Changed);
    }

    // The edit sessions keep their vertices; one at 0, 0 is as good as any.
    [Test]
    public async Task A_Vertex_Where_Nothing_Was_Before_Is_Projected()
    {
        var line = new WorldLine();

        line.Set<RouteVertex>([new(0, 0, 0)]);

        await Assert.That(line.Drawn(0)).IsEqualTo(Projection.ToWorld(0, 0));
    }

    [Test]
    public async Task The_World_Copy_Is_Taken_Once_And_Only_By_A_Line_With_Points()
    {
        var camera = Camera(0, 0, world: 1);
        var line = Line([0, 0], [0, 1]);

        await Assert.That(new WorldLine().Place(camera)).IsFalse();
        await Assert.That(line.Place(camera)).IsTrue();
        await Assert.That(line.Shift).IsEqualTo(1);
        await Assert.That(line.Place(camera)).IsFalse();
    }

    // West from the Greenwich meridian for more than a world, at 40 N and
    // then along the equator: the view at 20 W on the equator is crossed by
    // the copy one world east.
    [Test]
    [Arguments(0, 1)]
    [Arguments(1, 2)]
    public async Task A_Line_Longer_Than_A_World_Is_Drawn_In_The_Copy_Whose_Legs_Are_In_View(int world, int expected)
    {
        var line = Line([40, 0], [40, -120], [0, 120], [0, 0], [0, -40]);

        line.Place(Camera(0, -20, world: world));

        await Assert.That(line.Shift).IsEqualTo(expected);
    }

    [Test]
    public async Task A_Line_Whose_Far_End_Is_Nearest_The_View_Is_Drawn_A_World_Over()
    {
        var line = Line([0, 10], [0, -90], [0, 160]);

        line.Place(Camera(0, 150));

        await Assert.That(line.Shift).IsEqualTo(1);
    }

    // The far end of the copy a world back is nearer the middle of the view
    // than the first point, which keeps the line while it is on screen.
    [Test]
    [Arguments(2, 0, 0)]
    [Arguments(2, 1, 1)]
    [Arguments(4, 0, -1)]
    public async Task A_Line_Stays_With_Its_First_Point_While_That_Is_On_Screen(int zoom, int world, int expected)
    {
        var line = Line([0, 60], [0, 150], [0, -120], [0, -30]);

        line.Place(Camera(0, 0, zoom, world));

        await Assert.That(line.Shift).IsEqualTo(expected).Within(1e-9);
    }

    [Test]
    public async Task The_Middle_Of_A_Line_Is_The_Same_Whichever_Way_Round_Its_Points_Are()
    {
        var camera = Camera(0, 180);
        var (east, west) = (Line([0, 170], [0, -170]), Line([0, -170], [0, 170]));
        east.Place(camera);
        west.Place(camera);

        await Assert.That(east.DrawnCenterX).IsEqualTo(1).Within(1e-9);
        await Assert.That(west.DrawnCenterX).IsEqualTo(east.DrawnCenterX).Within(1e-9);
    }

    // The box of the line is 20 degrees square, 228 px at zoom 4; a finger
    // reaches 22 px about it.
    [Test]
    [Arguments(0, 0, true)]
    [Arguments(-124, 0, true)]
    [Arguments(124, 0, true)]
    [Arguments(0, -126, true)]
    [Arguments(0, 126, true)]
    [Arguments(-150, 0, false)]
    [Arguments(150, 0, false)]
    [Arguments(0, -150, false)]
    [Arguments(0, 150, false)]
    public async Task A_Pointer_May_Hit_Only_Near_The_Lines_Box(int dx, int dy, bool may)
    {
        var line = Line([10, -10], [-10, 10]);
        var camera = Camera(0, 0);
        var tester = new HitTester();
        tester.Begin(camera, new ScreenPoint(Width / 2 + dx, Height / 2 + dy), PointerKind.Touch);

        await Assert.That(line.MayHit(tester, 18)).IsEqualTo(may);
    }

    [Test]
    public async Task An_Empty_Line_Is_Under_No_Pointer()
    {
        var line = Line([0, 0], [0, 1]);
        line.Clear();
        var tester = new HitTester();
        tester.Begin(Camera(0, 0), new ScreenPoint(Width / 2, Height / 2), PointerKind.Touch);

        await Assert.That(line.MayHit(tester, 18)).IsFalse();
    }
}
