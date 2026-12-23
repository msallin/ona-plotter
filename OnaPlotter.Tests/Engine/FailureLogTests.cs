using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Interop;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="FailureLog"/>: a renderer entry point that throws every
/// frame logs its first failures in full and then one summary line per
/// <see cref="FailureLog.SummaryEvery"/>, not 60 lines a second.
/// </summary>
public class FailureLogTests
{
    [Test]
    public async Task The_First_Failures_Are_Logged_In_Full_Then_One_Line_Per_Hundred()
    {
        var logger = new RecordingLogger<FailureLogTests>();
        var log = new FailureLog(logger);
        var ex = new InvalidOperationException("layer");

        for (int i = 0; i < 250; i++) log.Log("Frame", ex);

        var errors = logger.Entries.Where(e => e.Level == LogLevel.Error).Select(e => e.Message).ToArray();
        await Assert.That(log.Count).IsEqualTo(250L);
        await Assert.That(errors.Length).IsEqualTo(FailureLog.LoggedInFull + 2);
        await Assert.That(errors.Take(FailureLog.LoggedInFull).All(m => m.StartsWith("[gl] Frame failed", StringComparison.Ordinal))).IsTrue();
        await Assert.That(errors[^2]).Contains("100 renderer entry points have failed");
        await Assert.That(errors[^1]).Contains("200 renderer entry points have failed; the last, Frame");
    }

    [Test]
    public async Task Each_Bridge_Has_Its_Own_Budget()
    {
        // A second map's bridge logs its first failure in full however
        // many the first one had.
        var logger = new RecordingLogger<FailureLogTests>();
        var first = new FailureLog(logger);
        var ex = new InvalidOperationException("layer");
        for (int i = 0; i < 50; i++) first.Log("Frame", ex);
        int before = logger.Entries.Count;

        var second = new FailureLog(logger);
        second.Log("Wake", ex);

        await Assert.That(logger.Entries.Count).IsEqualTo(before + 1);
        await Assert.That(logger.Entries[^1].Message).StartsWith("[gl] Wake failed");
        await Assert.That(second.Count).IsEqualTo(1L);
    }
}
