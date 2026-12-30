using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

/// <summary>What two tabs know of each other.</summary>
internal sealed class FakeTabHolds : ITabHolds
{
    private readonly Dictionary<string, string[]> _held = [];

    /// <summary>The tab that answers this one, if there is any.</summary>
    public FakeTabHolds? Other { get; set; }

    /// <summary>When set, the other tab's answer waits for it.</summary>
    public Task Answers { get; set; } = Task.CompletedTask;

    public Task SetHeldAsync(string topic, string[] ids)
    {
        _held[topic] = ids;
        return Task.CompletedTask;
    }

    public async Task<string[]> HeldElsewhereAsync(string topic)
    {
        await Answers;
        return Other?._held.GetValueOrDefault(topic) ?? [];
    }
}
