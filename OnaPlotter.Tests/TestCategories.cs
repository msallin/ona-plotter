namespace OnaPlotter.Tests;

/// <summary>
/// Test categories (<c>[Category(TestCategories.Perf)]</c>), so a run can
/// pick or leave out a kind of test with a tree-node filter.
/// </summary>
internal static class TestCategories
{
    /// <summary>A wall-clock budget (a time measured on the real clock,
    /// best of a few runs). Such a test can fail on a loaded machine
    /// without a regression; leave them out with
    /// <c>--treenode-filter "/*/*/*/*[Category!=Perf]"</c>, and run them
    /// alone with <c>[Category=Perf]</c>. Allocation tests are not perf
    /// tests: their bound is exact and machine independent.</summary>
    public const string Perf = "Perf";
}
