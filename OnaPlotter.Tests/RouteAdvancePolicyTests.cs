using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>Who moves the active route on, by what the server told and the
/// helm's own switch.</summary>
public class RouteAdvancePolicyTests
{
    [Test]
    // Not told yet, and a server without the setting: the switch counts.
    [Arguments(null, true, RouteAdvancer.ThisPlotter)]
    [Arguments(null, false, RouteAdvancer.None)]
    [Arguments("", true, RouteAdvancer.ThisPlotter)]
    [Arguments("", false, RouteAdvancer.None)]
    // A server with it: never this plotter.
    [Arguments("off", true, RouteAdvancer.None)]
    [Arguments("either", true, RouteAdvancer.Server)]
    [Arguments("either", false, RouteAdvancer.Server)]
    [Arguments("a mode of a later server", true, RouteAdvancer.Server)]
    public async Task Of(string? told, bool ownSwitch, RouteAdvancer expected)
    {
        var data = new NavigationData(TestClock.New());
        data.SeedServerAutoAdvance(
            told is null ? null : told.Length == 0 ? ServerAutoAdvance.Absent : ServerAutoAdvance.Parse(told),
            data.ServerAutoAdvanceRevision);

        await Assert.That(RouteAdvancePolicy.Of(data, new FakeSettings { AutoAdvanceWaypoints = ownSwitch })).IsEqualTo(expected);
    }
}
