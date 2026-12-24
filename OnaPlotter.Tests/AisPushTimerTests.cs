using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services;
using OnaPlotter.Tests.Engine;

namespace OnaPlotter.Tests;

/// <summary>When <see cref="AisPushTimer"/> pushes.</summary>
public class AisPushTimerTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);
    private readonly FakeTimeProvider _clock = new();
    private int _pushes;

    private FakePageVisibility _page = new();

    /// <summary>A timer on a page that says it is hidden or not, or says
    /// nothing yet (null).</summary>
    private AisPushTimer New(bool? hidden = false)
        => new(_clock, _page = new() { Initially = hidden }, () => _pushes++);

    private async Task NextPushAfter(TimeSpan wait)
    {
        int before = _pushes;
        _clock.Advance(wait - Tick);
        await Assert.That(_pushes).IsEqualTo(before);
        _clock.Advance(Tick);
        await Assert.That(_pushes).IsEqualTo(before + 1);
    }

    [Test]
    public async Task Pushes_After_The_Initial_Delay_And_Then_Every_Interval()
    {
        await using var timer = New();
        await NextPushAfter(AisPushTimer.InitialDelay);
        await NextPushAfter(AisPushTimer.Interval);
        await NextPushAfter(AisPushTimer.Interval);
    }

    [Test]
    public async Task A_New_Link_Does_Not_Wait_Out_The_Interval()
    {
        await using var timer = New();
        await NextPushAfter(AisPushTimer.InitialDelay);
        _clock.Advance(TimeSpan.FromSeconds(0.5));
        timer.Restart();
        await NextPushAfter(AisPushTimer.InitialDelay);
        await NextPushAfter(AisPushTimer.Interval);
    }

    [Test]
    public async Task A_Hidden_Page_Pushes_Nothing_Even_On_A_New_Link()
    {
        await using var timer = New();
        _page.OnHidden!(true);
        timer.Restart();
        _clock.Advance(TimeSpan.FromMinutes(5));
        await Assert.That(_pushes).IsEqualTo(0);

        _page.OnHidden!(false);
        await NextPushAfter(AisPushTimer.InitialDelay);
    }

    [Test]
    public async Task A_Page_Hidden_From_The_Start_Pushes_Once_It_Shows()
    {
        await using var timer = New(hidden: true);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await Assert.That(_pushes).IsEqualTo(0);

        _page.OnHidden!(false);
        await NextPushAfter(AisPushTimer.InitialDelay);
    }

    [Test]
    public async Task Told_Again_That_It_Shows_The_Pushes_Keep_Their_Pace()
    {
        await using var timer = New();
        await NextPushAfter(AisPushTimer.InitialDelay);
        _clock.Advance(AisPushTimer.Interval / 2);
        _page.OnHidden!(false);
        await NextPushAfter(AisPushTimer.Interval / 2);
    }

    [Test]
    public async Task Before_The_Page_Tells_Its_State_It_Counts_As_Showing()
    {
        await using var timer = New(hidden: null);
        await NextPushAfter(AisPushTimer.InitialDelay);
    }

    [Test]
    public async Task Once_Disposed_It_Hears_The_Page_No_More()
    {
        await New().DisposeAsync();
        await Assert.That(_page.Stopped).IsTrue();
    }
}
