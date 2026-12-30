using System.Runtime.Versioning;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Interop;

namespace OnaPlotter.Tests.Engine;

/// <summary>The small page modules of the chart (<see cref="GlPageVisibility"/>,
/// <see cref="GlKeyboard"/>, <see cref="GlEditCursor"/>,
/// <see cref="GlPageOverlay"/>): each works from its module's arrival, and asked
/// before that it does without.</summary>
[SupportedOSPlatform("browser")]
public class GlPageListenersTests
{
    private readonly HeldModules _modules = new();
    private readonly RecordingLogger<GlPageListenersTests> _log = new();
    private readonly List<string> _calls = [];
    private int _lastId;

    private string Calls => string.Join(", ", _calls);

    private int Attach(string what)
    {
        _calls.Add(what);
        return ++_lastId;
    }

    [Test]
    public async Task A_Watcher_Hears_The_Page_Hide_Until_It_Stops()
    {
        Action<bool>? page = null;
        var visibility = new GlPageVisibility(_log, _modules.Loader, onHidden =>
        {
            page = onHidden;
            return Attach("watch");
        }, id => _calls.Add($"unwatch {id}"));
        var heard = new List<bool>();

        var watch = visibility.Watch(heard.Add);
        visibility.Watch(heard.Add).Dispose();
        _modules.Arrive();
        page!(true);
        watch.Dispose();

        await Assert.That(heard).IsEquivalentTo([true]);
        await Assert.That(Calls).IsEqualTo("watch, unwatch 1");
    }

    private GlKeyboard NewKeyboard() => new(_modules.Loader,
        (keys, onKey) =>
        {
            onKey(keys[0], false);
            return Attach($"attach {keys[0]}");
        }, id => _calls.Add($"detach {id}"));

    [Test]
    public async Task The_Keyboard_Listens_For_The_Last_Keys_It_Was_Given_Until_It_Is_Detached()
    {
        var keyboard = NewKeyboard();
        var pressed = new List<string>();
        void OnKey(string key, bool shift) => pressed.Add(key);

        // The second set comes while the module loads, the third after.
        var first = keyboard.AttachAsync(["a"], OnKey);
        var second = keyboard.AttachAsync(["b"], OnKey);
        _modules.Arrive();
        await Task.WhenAll(first, second);
        await keyboard.AttachAsync(["c"], OnKey);
        keyboard.Detach();
        keyboard.Detach();

        await Assert.That(Calls).IsEqualTo("attach b, detach 1, attach c, detach 2");
        await Assert.That(string.Join(", ", pressed)).IsEqualTo("b, c");
    }

    [Test]
    public async Task A_Keyboard_Module_That_Does_Not_Load_Is_The_Callers_To_Report()
    {
        var attach = NewKeyboard().AttachAsync(["a"], (_, _) => { });
        _modules.Fail(new InvalidOperationException("404"));

        await Assert.That(async () => await attach).Throws<InvalidOperationException>();
        await Assert.That(_calls).IsEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_Crosshair_Asked_For_Before_The_Module_Is_There_Shows_Once_It_Is(bool stillMeasuring)
    {
        var cursor = new GlEditCursor("mapDiv", _log, _modules.Loader, (element, on) => _calls.Add($"{element} {on}"));
        cursor.SetCrosshair(true);
        cursor.SetCrosshair(stillMeasuring);
        await Assert.That(_calls).IsEmpty();

        _modules.Arrive();
        await Assert.That(Calls).IsEqualTo(stillMeasuring ? "mapDiv True" : "");
        _calls.Clear();
        cursor.SetCrosshair(!stillMeasuring);

        await Assert.That(Calls).IsEqualTo($"mapDiv {!stillMeasuring}");
    }

    [Test]
    public async Task What_Lies_Over_The_Chart_Is_Asked_Of_The_Page_Once_The_Module_Is_There()
    {
        var overlay = new GlPageOverlay("mapDiv", _log, _modules.Loader, (element, x, y) => element == "mapDiv" && x == 100 && y == 40,
            ms => _calls.Add($"vibrate {ms}"));
        overlay.Vibrate(10);
        await Assert.That(overlay.Covers(new ScreenPoint(100, 40))).IsFalse();

        _modules.Arrive();
        overlay.Vibrate(20);

        await Assert.That(overlay.Covers(new ScreenPoint(100, 40))).IsTrue();
        await Assert.That(overlay.Covers(new ScreenPoint(40, 100))).IsFalse();
        await Assert.That(Calls).IsEqualTo("vibrate 20");
    }
}
