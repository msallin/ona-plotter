using Microsoft.Extensions.Logging;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins how a failing step of the per-tick chart update reaches the helm and
/// the server log: once per failure streak, again after a recovery, and
/// without the steps beside it.
/// </summary>
public class TickFailureReporterTests
{
    private readonly RecordingLogger<TickFailureReporter> _logger = new();
    private readonly FakeToastService _toasts = new();
    private readonly TickFailureReporter _sut;

    public TickFailureReporterTests() => _sut = new(_logger, _toasts);

    private static void Break() => throw new InvalidOperationException("x");

    private static Task BreakLater() => Task.FromException(new InvalidOperationException("x"));

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Step_That_Fails_Every_Tick_Is_Told_Of_Once_Until_It_Succeeds(bool isAsync)
    {
        for (int i = 0; i < 10; i++) await StepAsync(fails: true);

        await Assert.That(_logger.Entries.Select(e => (e.Level, e.Message)))
            .IsEquivalentTo([(LogLevel.Error, "[data tick] draw failed")]);
        await Assert.That(_toasts.Shown).IsEquivalentTo([(ToastLevel.Error, TickFailureReporter.ToastMessage)]);

        await StepAsync(fails: false);
        await Assert.That(_logger.Entries.Count).IsEqualTo(1);
        await StepAsync(fails: true);

        await Assert.That(_logger.Entries.Count).IsEqualTo(2);
        await Assert.That(_toasts.Shown.Count).IsEqualTo(2);

        Task StepAsync(bool fails)
        {
            if (isAsync) return _sut.RunAsync("draw", fails ? BreakLater : () => Task.CompletedTask);
            _sut.Run("draw", fails ? Break : () => { });
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task Steps_Beside_A_Failing_One_Neither_End_Its_Streak_Nor_Share_It()
    {
        for (int i = 0; i < 3; i++)
        {
            _sut.Run("draw", Break);
            _sut.Run("route", i == 1 ? Break : () => { });
        }

        await Assert.That(_logger.Entries.Select(e => e.Message))
            .IsEquivalentTo(["[data tick] draw failed", "[data tick] route failed"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Step_Over_Its_State_Gets_It_And_Fails_Like_Any_Other(bool isAsync)
    {
        var seen = new List<int>();

        if (isAsync)
        {
            await _sut.RunAsync("draw", seen, static s => { s.Add(1); return Task.CompletedTask; });
            await _sut.RunAsync("draw", 0, static _ => BreakLater());
        }
        else
        {
            _sut.Run("draw", seen, static s => s.Add(1));
            _sut.Run("draw", 0, static _ => Break());
        }

        await Assert.That(seen).IsEquivalentTo([1]);
        await Assert.That(_logger.Entries.Select(e => e.Message)).IsEquivalentTo(["[data tick] draw failed"]);
    }

    [Test]
    public async Task A_Page_That_Left_During_A_Step_Is_No_Failure()
    {
        _sut.Run("draw", () => throw new ObjectDisposedException("page"));

        await Assert.That(_logger.Entries).IsEmpty();
        await Assert.That(_toasts.Shown).IsEmpty();
    }
}
