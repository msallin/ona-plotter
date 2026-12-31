using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using static OnaPlotter.Tests.Engine.ViewRig;

namespace OnaPlotter.Tests.Engine;

/// <summary>The keyboard shortcuts (<see cref="KeyboardLayer"/>) on a <see cref="ViewRig"/>.</summary>
public class KeyboardLayerTests
{
    [Test]
    public async Task The_Arrows_Pan_A_Fifth_Of_The_View_In_Screen_Directions_Shift_All_Of_It()
    {
        var r = new ViewRig(bearing: 90);
        await r.View.EnableKeyboardShortcutsAsync(["f", "+"]);
        var keys = r.Keys!;
        await Assert.That(keys.Keys).IsEquivalentTo(["f", "+"]);

        var above = r.Cam.ScreenToWorld(new ScreenPoint(W / 2, H / 2 - H / 5));
        keys.Press(KeyboardLayer.ArrowUp);
        r.Bridge.Settle(200);
        await Assert.That(Px(r.Cam.WorldToScreen(above), r.Cam.ViewportCenter)).IsLessThan(1e-6);

        var below = r.Cam.ScreenToWorld(new ScreenPoint(W / 2, H / 2 + H / 5));
        keys.Press(KeyboardLayer.ArrowDown);
        r.Bridge.Settle(200);
        await Assert.That(Px(r.Cam.WorldToScreen(below), r.Cam.ViewportCenter)).IsLessThan(1e-6);

        foreach (var (key, x) in new[] { (KeyboardLayer.ArrowLeft, -W / 5), (KeyboardLayer.ArrowRight, W / 5) })
        {
            var side = r.Cam.ScreenToWorld(new ScreenPoint(W / 2 + x, H / 2));
            keys.Press(key);
            r.Bridge.Settle(200);
            await Assert.That(Px(r.Cam.WorldToScreen(side), r.Cam.ViewportCenter)).IsLessThan(1e-6);
        }

        var right = r.Cam.ScreenToWorld(new ScreenPoint(W / 2 + W, H / 2));
        keys.Press(KeyboardLayer.ArrowRight, shift: true);
        r.Bridge.Settle(200);
        await Assert.That(Px(r.Cam.WorldToScreen(right), r.Cam.ViewportCenter)).IsLessThan(1e-6);
    }

    [Test]
    public async Task An_Arrow_Breaks_Follow_And_A_Bound_Key_Reaches_The_Page()
    {
        var r = new ViewRig();
        r.View.SetFollow(true);
        r.Fix();
        await r.View.EnableKeyboardShortcutsAsync(["f"]);

        r.Keys!.Press(KeyboardLayer.ArrowLeft);
        r.Bridge.Settle(200);
        r.Keys.Press("f");
        r.Keys.Press("q"); // not bound: nothing
        await r.Calls();

        await Assert.That(r.Page.Calls.Where(c => c != "bounds")).IsEquivalentTo(["follow False", "key f"]);
    }

    [Test]
    public async Task A_Teardown_While_The_Listener_Loads_Wins()
    {
        var input = new SlowKeyboardInput();
        var r = new ViewRig(keyboard: false);
        var log = new RecordingLogger<KeyboardLayerTests>();
        var view = new ViewLayer(r.Host, r.Page, log, r.Edits, TestClock.New(), input);

        var enable = view.EnableKeyboardShortcutsAsync(["f"]);
        view.Dispose();
        input.Loaded.SetResult();
        await enable;

        await Assert.That(input.Attached).IsFalse();
    }

    // A listener whose module takes a while to load.
    private sealed class SlowKeyboardInput : IKeyboardInput
    {
        public TaskCompletionSource Loaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Attached { get; private set; }

        public async Task AttachAsync(string[] keys, Action<string, bool> onKey)
        {
            await Loaded.Task;
            Attached = true;
        }

        public void Detach() => Attached = false;
    }

    [Test]
    public async Task Teardown_Detaches_The_Keyboard()
    {
        var r = new ViewRig();
        await r.View.EnableKeyboardShortcutsAsync(["f"]);
        r.View.Dispose();
        await Assert.That(r.Keys!.IsAttached).IsFalse();
        await Assert.That(r.Keys.Detaches).IsEqualTo(1);

        var none = new ViewRig(keyboard: false);
        await none.View.EnableKeyboardShortcutsAsync(["f"]);
        none.View.Dispose();
    }

    [Test]
    public async Task A_Keyboard_That_Fails_To_Detach_Is_Logged_And_Its_Keys_Do_Nothing()
    {
        var r = new ViewRig(keyboard: false);
        var log = new RecordingLogger<KeyboardLayerTests>();
        var input = new FakeKeyboardInput { DetachThrows = true };
        var view = new ViewLayer(r.Host, r.Page, log, r.Edits, TestClock.New(), input);
        await view.EnableKeyboardShortcutsAsync(["f"]);

        view.Dispose();

        await Assert.That(input.Detaches).IsEqualTo(1);
        await Assert.That(log.Entries.Count).IsEqualTo(1);
        r.Bridge.Settle(200);
        input.Press(KeyboardLayer.ArrowLeft);
        input.Press("f");
        await view.CallbacksRun;
        await Assert.That(r.Bridge.FrameRequested).IsFalse();
        await Assert.That(r.Page.Calls).DoesNotContain("key f");
    }

    [Test]
    public async Task A_Keyboard_That_Fails_To_Attach_Is_Logged_And_Never_Detached()
    {
        var r = new ViewRig(keyboard: false);
        var log = new RecordingLogger<KeyboardLayerTests>();
        var input = new MissingKeyboardInput();
        var view = new ViewLayer(r.Host, r.Page, log, r.Edits, TestClock.New(), input);

        await view.EnableKeyboardShortcutsAsync(["f"]);
        view.Dispose();

        await Assert.That(log.Entries.Single().Message).Contains("failed to attach");
        await Assert.That(input.Detached).IsFalse();
    }

    // A listener whose module does not load.
    private sealed class MissingKeyboardInput : IKeyboardInput
    {
        public bool Detached { get; private set; }

        public Task AttachAsync(string[] keys, Action<string, bool> onKey) =>
            Task.FromException(new InvalidOperationException("no module"));

        public void Detach() => Detached = true;
    }
}
