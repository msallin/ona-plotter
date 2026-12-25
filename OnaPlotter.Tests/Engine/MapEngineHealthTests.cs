using OnaPlotter.Engine;

namespace OnaPlotter.Tests.Engine;

/// <summary>What the page hears of the engine through
/// <see cref="MapEngineHealth"/>.</summary>
public class MapEngineHealthTests
{
    [Test]
    public async Task FirstFrame_Fires_Once()
    {
        var health = new MapEngineHealth();
        int fired = 0;
        health.FirstFrame += () => fired++;

        health.RaiseFirstFrame();
        health.RaiseFirstFrame();

        await Assert.That(fired).IsEqualTo(1);
        await Assert.That(health.HasDrawnFirstFrame).IsTrue();
    }

    [Test]
    public async Task It_Forwards_The_Gpu_Signals()
    {
        var health = new MapEngineHealth();
        var seen = new List<string>();
        health.ContextLost += () => seen.Add("lost");
        health.ContextRestored += () => seen.Add("restored");
        health.TilesStalled += () => seen.Add("stalled");

        health.RaiseContextLost();
        health.RaiseContextRestored();
        health.RaiseTilesStalled();

        await Assert.That(string.Join(",", seen)).IsEqualTo("lost,restored,stalled");
    }
}
