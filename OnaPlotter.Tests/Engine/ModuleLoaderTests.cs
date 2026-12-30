using Microsoft.Extensions.Logging;

namespace OnaPlotter.Tests.Engine;

/// <summary>The engine's modules: each loaded once, one that failed asked for
/// again under a name and a URL that neither the runtime nor the browser
/// remembers as failed.</summary>
public class ModuleLoaderTests
{
    private const string Url = "./js/gl/glPopup.js";

    private readonly HeldModules _modules = new();
    private readonly RecordingLogger<ModuleLoaderTests> _log = new();

    [Test]
    public async Task A_Module_Loads_Once_For_All_Who_Ask()
    {
        var first = _modules.Loader.Load("glPopup", Url);
        var second = _modules.Loader.Load("glPopup", Url);
        await Assert.That(_modules.Loader.IsLoaded("glPopup")).IsFalse();
        _modules.Arrive();
        await Task.WhenAll(first, second, _modules.Loader.Load("glPopup", Url));

        await Assert.That(_modules.Loader.IsLoaded("glPopup")).IsTrue();
        await Assert.That(_modules.Loader.IsLoaded("glVisibility")).IsFalse();
        // Bound to its real name only once it is there.
        await Assert.That(string.Join(", ", _modules.Asked)).IsEqualTo($"glPopup:0 {Url}, glPopup {Url}");
    }

    [Test]
    public async Task A_Module_That_Failed_Is_Asked_For_Again_Under_A_New_Name_And_Url()
    {
        for (int i = 0; i < 2; i++)
        {
            var load = _modules.Loader.Load("glPopup", Url);
            _modules.Fail(new InvalidOperationException("404"));
            await Assert.That(async () => await load).Throws<InvalidOperationException>();
            await Assert.That(_modules.Loader.IsLoaded("glPopup")).IsFalse();
        }

        var third = _modules.Loader.Load("glPopup", Url);
        _modules.Arrive();
        await third;
        // One after the other: two that wait together go on in any order.
        await _modules.Loader.Load("glVisibility", "./js/gl/glVisibility.js");

        await Assert.That(string.Join(", ", _modules.Asked)).IsEqualTo(
            $"glPopup:0 {Url}, glPopup:1 {Url}#1, glPopup:2 {Url}#2, glPopup {Url}#2, "
            + "glVisibility:0 ./js/gl/glVisibility.js, glVisibility ./js/gl/glVisibility.js");
    }

    [Test]
    public async Task One_Who_Gives_Up_Waiting_Leaves_The_Load_To_The_Next()
    {
        using var gaveUp = new CancellationTokenSource();
        var first = _modules.Loader.Load("gl", Url).WaitAsync(gaveUp.Token);
        await gaveUp.CancelAsync();
        await Assert.That(async () => await first).Throws<OperationCanceledException>();

        var second = _modules.Loader.Load("gl", Url);
        _modules.Arrive();
        await second;

        await Assert.That(_modules.Asked.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Module_Counts_As_Loaded_Once_It_Is_Connected(bool cancelled)
    {
        _modules.Arrive();
        Exception why = cancelled ? new OperationCanceledException() : new InvalidOperationException("no exports");
        await Assert.That(async () => await _modules.Loader.Load("gl", Url, () => throw why)).ThrowsException();
        await Assert.That(_modules.Loader.IsLoaded("gl")).IsFalse();

        // It is tried again, on the module that did load.
        int connected = 0;
        Task Connect()
        {
            connected++;
            return Task.CompletedTask;
        }
        await _modules.Loader.Load("gl", Url, Connect);
        await _modules.Loader.Load("gl", Url, Connect);

        await Assert.That(connected).IsEqualTo(1);
        await Assert.That(_modules.Loader.IsLoaded("gl")).IsTrue();
        await Assert.That(_modules.Asked.Any(a => a.Contains('#'))).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task What_Fails_To_Start_Is_Logged_And_Reaches_Nobody(bool loads)
    {
        int ran = 0;
        var start = _modules.Loader.Start("glPopup", Url, _log, "the popup frame", () =>
        {
            ran++;
            throw new InvalidOperationException("no host");
        });
        if (loads) _modules.Arrive();
        else _modules.Fail(new InvalidOperationException("404"));
        await start;

        await Assert.That(ran).IsEqualTo(loads ? 1 : 0);
        await Assert.That(_log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
        await Assert.That(_log.Entries[0].Message).StartsWith("[map] the popup frame failed to start");
    }
}
