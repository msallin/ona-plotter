using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using OnaPlotter.Components.Layout;
using OnaPlotter.Models;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// What the helm can do about an alarm, on its text in the banner and with the
/// buttons of the log. A full hold is in <see cref="MainLayoutMapTopbarTests"/>,
/// "Next WP" too.
/// </summary>
public class AlarmActionsTests
{
    private const string Text = ".alarm-body-hold";
    private const string Button = ".alarm-action-danger";

    private static readonly AlarmInfo Danger = AlarmFixture.Alarm(AlarmSeverity.Danger);

    private sealed class Rig : IAsyncDisposable
    {
        public AlarmFixture Page { get; } = new();
        public IRenderedComponent<AlarmActions> Cut { get; }

        /// <param name="alarm">The one alarm that stands.</param>
        /// <param name="held">What the helm holds; the text's for a banner.</param>
        public Rig(AlarmInfo alarm, string held = Button)
        {
            Page.Raise(alarm);
            Cut = Page.Render<AlarmActions>(p =>
            {
                p.Add(a => a.Alarm, alarm);
                if (held == Text) p.AddChildContent("<strong>CPA</strong>");
            });
        }

        public bool Stands => Page.Alarms.ActiveAlarms.Count > 0;

        public Task OnAsync(string selector, Func<IElement, Task> act) => Cut.InvokeAsync(() => act(Cut.Find(selector)));

        public Task WaitAsync(int ms)
        {
            Page.Time.Advance(TimeSpan.FromMilliseconds(ms));
            // The renderer runs what the timer released; it outlives the page.
            return Page.Renderer.Dispatcher.InvokeAsync(() => { });
        }

        public ValueTask DisposeAsync() => Page.DisposeAsync();
    }

    private static KeyboardEventArgs Key(string key, bool repeat = false) => new() { Key = key, Repeat = repeat };

    [Test]
    [Arguments(Text, "up")]
    [Arguments(Button, "up")]
    [Arguments(Text, "leave")]
    [Arguments(Text, "cancel")]
    [Arguments(Text, "blur")]
    public async Task A_Press_Let_Go_Too_Soon_Dismisses_Nothing(string held, string end)
    {
        await using var rig = new Rig(Danger, held);

        await rig.OnAsync(held, e => e.PointerDownAsync(new()));
        await Assert.That(rig.Cut.FindAll(".alarm-holding")).Count().IsEqualTo(1);
        await rig.WaitAsync(500);
        await rig.OnAsync(held, e => end switch
        {
            "up" => e.PointerUpAsync(new()),
            "leave" => e.PointerLeaveAsync(new()),
            "cancel" => e.PointerCancelAsync(new()),
            _ => e.BlurAsync(new()),
        });
        await Assert.That(rig.Cut.FindAll(".alarm-holding")).IsEmpty();
        await rig.WaitAsync(500);

        await Assert.That(rig.Stands).IsTrue();
    }

    [Test]
    public async Task A_Second_Press_Counts_From_Its_Own_Start()
    {
        await using var rig = new Rig(Danger, Text);

        await rig.OnAsync(Text, e => e.PointerDownAsync(new()));
        await rig.WaitAsync(500);
        await rig.OnAsync(Text, e => e.PointerDownAsync(new()));
        await rig.WaitAsync(500);
        await Assert.That(rig.Stands).IsTrue();

        await rig.WaitAsync(100);
        await Assert.That(rig.Stands).IsFalse();
    }

    [Test]
    [Arguments(" ")]
    [Arguments("Enter")]
    public async Task A_Key_Held_As_Long_Dismisses_Too(string key)
    {
        await using var rig = new Rig(Danger, Text);

        await rig.OnAsync(Text, e => e.KeyDownAsync(Key(key)));
        await rig.WaitAsync(300);
        // Neither the key's repeats nor another key start or end it.
        await rig.OnAsync(Text, e => e.KeyDownAsync(Key(key, repeat: true)));
        await rig.OnAsync(Text, e => e.KeyDownAsync(Key("Shift")));
        await rig.OnAsync(Text, e => e.KeyUpAsync(Key("Shift")));
        await rig.WaitAsync(300);

        await Assert.That(rig.Stands).IsFalse();
    }

    [Test]
    public async Task A_Key_Let_Go_Too_Soon_Dismisses_Nothing()
    {
        await using var rig = new Rig(Danger);

        await rig.OnAsync(Button, e => e.KeyDownAsync(Key(" ")));
        await rig.WaitAsync(500);
        await rig.OnAsync(Button, e => e.KeyUpAsync(Key(" ")));
        await rig.WaitAsync(500);

        await Assert.That(rig.Stands).IsTrue();
    }

    [Test]
    [Arguments(Text)]
    [Arguments(Button)]
    public async Task A_Hold_Ends_With_What_Is_Held(string held)
    {
        // The log is closed under the finger, or the banner's alarm went.
        await using var rig = new Rig(Danger, held);

        await rig.OnAsync(held, e => e.PointerDownAsync(new()));
        await rig.Page.DisposeComponentsAsync();
        await rig.WaitAsync(1000);

        await Assert.That(rig.Stands).IsTrue();
    }

    [Test]
    public async Task A_Hold_Ends_When_The_Alarm_Is_No_Danger_Any_More()
    {
        await using var rig = new Rig(Danger, Text);

        await rig.OnAsync(Text, e => e.PointerDownAsync(new()));
        rig.Cut.Render(p => p.Add(a => a.Alarm, AlarmFixture.Alarm(AlarmSeverity.Warn)));
        await rig.WaitAsync(600);

        await Assert.That(rig.Stands).IsTrue();
        await Assert.That(rig.Cut.FindAll(Text)).IsEmpty();
    }

    [Test]
    [Arguments(AlarmSeverity.Danger, "urn:a", false, "Mute|Snooze 10 m|Hold to dismiss")]
    [Arguments(AlarmSeverity.Danger, null, false, "Mute|Hold to dismiss")]
    [Arguments(AlarmSeverity.Danger, "urn:a", true, "Hold to dismiss")]
    [Arguments(AlarmSeverity.Warn, "urn:a", false, "Mute|Snooze 10 m|Dismiss")]
    public async Task The_Buttons_Are_Those_The_Alarm_Allows(AlarmSeverity severity, string? target, bool lifeSafety, string buttons)
    {
        await using var rig = new Rig(AlarmFixture.Alarm(severity, target, lifeSafety));

        await Assert.That(string.Join('|', rig.Cut.FindAll("button").Select(b => b.TextContent.Trim()))).IsEqualTo(buttons);
    }

    [Test]
    public async Task A_Tap_On_The_Text_Of_A_Warning_Does_Nothing()
    {
        await using var rig = new Rig(AlarmFixture.Alarm(AlarmSeverity.Warn), Text);

        await Assert.That(rig.Cut.Find(".alarm-body").Attributes.Select(a => a.Name)).IsEquivalentTo(["class"]);
        await Assert.That(rig.Cut.Find(".alarm-body").TextContent.Trim()).IsEqualTo("CPA");
    }

    [Test]
    public async Task Mute_Leaves_The_Alarm_Standing()
    {
        await using var rig = new Rig(Danger);

        await rig.OnAsync(".alarm-mute", e => e.ClickAsync(new()));

        await Assert.That(rig.Page.Alarms.ActiveAlarms.Single().Audible).IsFalse();
    }

    [Test]
    [Arguments(".alarm-snooze:not(.alarm-mute)", DismissReason.UserSnoozed)]
    [Arguments(".alarm-dismiss", DismissReason.UserDismissed)]
    public async Task Snooze_And_Dismiss_Take_The_Alarm_Away(string button, DismissReason reason)
    {
        await using var rig = new Rig(AlarmFixture.Alarm(AlarmSeverity.Warn));

        await rig.OnAsync(button, e => e.ClickAsync(new()));

        await Assert.That(rig.Stands).IsFalse();
        await Assert.That(rig.Page.Alarms.DismissedHistory.Single().Reason).IsEqualTo(reason);
    }

    [Test]
    public async Task A_Release_That_Comes_Right_After_The_Time_Still_Counts()
    {
        await using var rig = new Rig(Danger, Text);
        await rig.OnAsync(Text, e => e.PointerDownAsync(new()));

        await rig.OnAsync(Text, e =>
        {
            // The timer goes off while the page is at the release.
            var renderer = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            rig.Page.Time.Advance(TimeSpan.FromMilliseconds(600));
            SynchronizationContext.SetSynchronizationContext(renderer);
            return e.PointerUpAsync(new());
        });
        await rig.WaitAsync(0);

        await Assert.That(rig.Stands).IsTrue();
    }
}
