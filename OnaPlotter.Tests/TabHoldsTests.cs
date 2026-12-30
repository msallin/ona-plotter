using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

/// <summary>What the tabs tell each other is open. Without an answer nothing
/// counts as open elsewhere, so a route draft is still offered.</summary>
public class TabHoldsTests
{
    private readonly RecordingLogger<TabHolds> _log = new();

    [Test]
    public async Task The_Other_Tabs_Are_Told_And_Asked()
    {
        var calls = new List<string>();
        var tabs = new TabHolds(new ScriptedJs((identifier, args) =>
        {
            calls.Add($"{identifier} {string.Join(" ", args.Select(a => a is string[] ids ? string.Join("+", ids) : a))}");
            return identifier == "heldElsewhere" ? new[] { "edit-3" } : null;
        }).Runtime, _log);

        await tabs.SetHeldAsync("topic", ["edit-1", "edit-2"]);
        await Assert.That(await tabs.HeldElsewhereAsync("topic")).IsEquivalentTo(["edit-3"]);

        await Assert.That(string.Join(", ", calls)).IsEqualTo(
            $"import {TabHolds.ModulePath}, setHeld topic edit-1+edit-2, heldElsewhere topic {TabHolds.WaitMs}");
    }

    public static IEnumerable<(Func<Exception> Why, int Logged)> Failures() =>
        [(() => new JSException("404"), 2), (() => new JSDisconnectedException("gone"), 0)];

    [Test]
    [MethodDataSource(nameof(Failures))]
    public async Task Without_An_Answer_Nothing_Is_Open_Elsewhere(Func<Exception> why, int logged)
    {
        var tabs = new TabHolds(new ScriptedJs((_, _) => throw why()).Runtime, _log);

        await tabs.SetHeldAsync("topic", ["edit-1"]);
        await Assert.That(await tabs.HeldElsewhereAsync("topic")).IsEmpty();

        await Assert.That(_log.Entries.Count(e => e.Level == LogLevel.Error)).IsEqualTo(logged);
        await Assert.That(_log.Entries.Count).IsEqualTo(logged);
    }
}
