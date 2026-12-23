// Per-test ceiling. A test parked on an un-advanced fake timer or a
// never-completed task otherwise hangs the whole run with no hint of
// which test it was; with the ceiling it fails by name. The slowest
// test takes ~2 s by itself, so a minute only trips on a genuine hang.
[assembly: Timeout(60_000)]

namespace OnaPlotter.Tests;

/// <summary>
/// Process-wide test settings applied once before any test runs.
/// </summary>
public static class TestAssemblySetup
{
    /// <summary>bUnit's <c>WaitForState</c> / <c>WaitForAssertion</c>
    /// give up after <see cref="Bunit.BunitContext.DefaultWaitTimeout"/>
    /// (1 s by default). That is a safety net, not a pacing value: a
    /// passing wait returns as soon as its condition holds. One second is
    /// short enough to trip when the whole suite runs in parallel on a
    /// loaded CI runner, so raise it to a bound only a broken component
    /// reaches.</summary>
    [Before(Assembly)]
    public static void RaiseBunitWaitTimeout() =>
        Bunit.BunitContext.DefaultWaitTimeout = TimeSpan.FromSeconds(10);
}
