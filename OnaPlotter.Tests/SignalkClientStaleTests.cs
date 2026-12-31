using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>When <see cref="SignalkClient.IsDataStale"/> says an open link is
/// quiet.</summary>
public class SignalkClientStaleTests
{
    [Test]
    public async Task IsDataStale_BeforeConnect_IsFalse()
    {
        var c = TestSignalkClient.New();

        await Assert.That(c.IsConnected).IsFalse();
        await Assert.That(c.IsDataStale).IsFalse();
    }

    [Test]
    public async Task IsDataStale_Once_Nothing_Arrived_For_Over_Five_Seconds()
    {
        var time = TestClock.New();
        var c = TestSignalkClient.New(time);

        // From the connect on, before anything arrived.
        c.MarkConnectionOpened();
        time.Advance(TimeSpan.FromSeconds(5));
        await Assert.That(c.IsDataStale).IsFalse();

        c.ProcessMessage("{}");
        time.Advance(TimeSpan.FromSeconds(5));
        await Assert.That(c.IsDataStale).IsFalse();

        time.Advance(TimeSpan.FromTicks(1));
        await Assert.That(c.IsDataStale).IsTrue();
    }
}
