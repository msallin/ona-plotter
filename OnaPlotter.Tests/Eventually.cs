using System.Runtime.CompilerServices;

namespace OnaPlotter.Tests;

/// <summary>Waits for fire-and-forget work that has no task to await.</summary>
internal static class Eventually
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    /// <summary>Returns once <paramref name="condition"/> holds; throws, naming
    /// <paramref name="what"/>, after 10 s of real time. The delay only yields
    /// between two looks: nothing waits on it.</summary>
    public static async Task Is(Func<bool> condition,
        [CallerArgumentExpression(nameof(condition))] string what = "")
    {
        var deadline = DateTime.UtcNow + Limit;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for: {what}");
            await Task.Delay(1);
        }
    }
}
