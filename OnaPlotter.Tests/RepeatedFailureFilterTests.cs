using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the per-tick log gate: first failure of a kind through, repeats
/// dropped until that kind (or everything) recovers.
/// </summary>
public class RepeatedFailureFilterTests
{
    [Test]
    public async Task FirstFailure_IsReported_RepeatsAreNot()
    {
        var filter = new RepeatedFailureFilter();
        await Assert.That(filter.ShouldReport("applyFrame")).IsTrue();
        await Assert.That(filter.ShouldReport("applyFrame")).IsFalse();
        await Assert.That(filter.ShouldReport("applyFrame")).IsFalse();
    }

    [Test]
    public async Task Kinds_AreIndependent()
    {
        var filter = new RepeatedFailureFilter();
        filter.ShouldReport("applyFrame");
        await Assert.That(filter.ShouldReport("panTo")).IsTrue();
    }

    [Test]
    public async Task Recovered_ReportsTheNextFailureAgain()
    {
        var filter = new RepeatedFailureFilter();
        filter.ShouldReport("applyFrame");
        filter.ShouldReport("panTo");
        filter.Recovered("applyFrame");
        await Assert.That(filter.ShouldReport("applyFrame")).IsTrue();
        await Assert.That(filter.ShouldReport("panTo")).IsFalse();
    }

    [Test]
    public async Task RecoveredAll_ReportsEveryKindAgain()
    {
        // A data tick that completes clears every logged tick failure.
        var filter = new RepeatedFailureFilter();
        filter.ShouldReport("interop");
        filter.ShouldReport("System.InvalidOperationException");
        filter.RecoveredAll();
        await Assert.That(filter.ShouldReport("interop")).IsTrue();
        await Assert.That(filter.ShouldReport("System.InvalidOperationException")).IsTrue();
    }

    [Test]
    public async Task RecoveredAll_OnAnEmptyFilter_IsANoOp()
    {
        var filter = new RepeatedFailureFilter();
        filter.RecoveredAll();
        await Assert.That(filter.ShouldReport("interop")).IsTrue();
    }
}
