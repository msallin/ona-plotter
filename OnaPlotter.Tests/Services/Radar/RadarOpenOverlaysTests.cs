using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Services.Radar;

/// <summary>
/// What is known of an overlay ends with it, whatever the chart still answers,
/// and a view is replaced only by a change of its own. The course of an overlay
/// through the manager is in <see cref="RadarOverlayManagerTests"/>.
/// </summary>
public class RadarOpenOverlaysTests
{
    private static readonly DateTime T0 = TestClock.FixedUtcNow;

    private readonly RadarOpenOverlays _overlays = new();

    [Test]
    public async Task What_The_Chart_Took_While_The_Overlay_Ended_Is_Not_Held_For_The_Next()
    {
        var moved = new RadarAntennaOffset(3, 1);
        _overlays.Open("nav1", 1852, default);
        _overlays.Clear();

        _overlays.SetRange("nav1", 3704);
        _overlays.SetOffset("nav1", moved);

        await Assert.That(_overlays.LacksRange("nav1", 926)).IsFalse();
        await Assert.That(_overlays.LacksOffset("nav1", default)).IsFalse();
        _overlays.Open("nav1", 1852, default);
        await Assert.That(_overlays.LacksRange("nav1", 3704)).IsTrue();
        await Assert.That(_overlays.LacksOffset("nav1", moved)).IsTrue();
    }

    [Test]
    public async Task A_Start_That_Failed_Leaves_Nothing_And_The_Open_Ones_As_They_Were()
    {
        _overlays.Open("nav1", 1852, default);
        var ids = _overlays.Ids;
        var states = _overlays.StreamStates;

        _overlays.BeginStart("nav2");
        await Assert.That(_overlays.Report("nav2", RadarStreamState.NoHeading, T0)).IsTrue();
        await Assert.That(_overlays.IsOpen("nav2")).IsFalse();
        await Assert.That(_overlays.StreamStates["nav2"]).IsEqualTo(RadarStreamState.NoHeading);
        _overlays.Close("nav2");
        _overlays.EndStart();

        await Assert.That(_overlays.Report("nav2", RadarStreamState.Closed, T0)).IsFalse();
        await Assert.That(_overlays.IsWithoutHeadingSince("nav2", T0)).IsFalse();
        await Assert.That(_overlays.StreamStates).IsEmpty();
        // The states held by a view from before the start stay as they were.
        await Assert.That(states).IsEmpty();
        await Assert.That(_overlays.Ids).IsSameReferenceAs(ids);
    }

    [Test]
    public async Task Closing_One_Overlay_Keeps_The_State_Of_The_Other()
    {
        _overlays.Open("nav1", 1852, default);
        _overlays.Open("nav2", 1852, default);
        _overlays.Report("nav2", RadarStreamState.Live, T0);
        var states = _overlays.StreamStates;

        _overlays.Close("nav1");

        await Assert.That(_overlays.Ids).IsEquivalentTo(["nav2"]);
        await Assert.That(_overlays.StreamStates).IsSameReferenceAs(states);
    }

    [Test]
    public async Task Without_A_Heading_Counts_From_The_First_Report_Until_Another_State()
    {
        var later = T0.AddSeconds(1);
        _overlays.Open("nav1", 1852, default);

        await Assert.That(_overlays.Report("nav1", RadarStreamState.NoHeading, T0)).IsTrue();
        await Assert.That(_overlays.Report("nav1", RadarStreamState.NoHeading, later)).IsFalse();
        await Assert.That(_overlays.IsWithoutHeadingSince("nav1", T0)).IsTrue();

        _overlays.Report("nav1", RadarStreamState.Live, later);
        await Assert.That(_overlays.IsWithoutHeadingSince("nav1", T0)).IsFalse();
    }
}
