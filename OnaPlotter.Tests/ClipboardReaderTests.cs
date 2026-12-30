using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

/// <summary>Pasting is a help, never a must: whatever the browser refuses, the
/// dialog goes on and the helm types.</summary>
public class ClipboardReaderTests
{
    private readonly RecordingLogger<ClipboardReader> _log = new();

    private async Task<(bool CanRead, string? Text)> UseAllAsync(ClipboardReader clipboard)
    {
        await clipboard.ReplaceOnPasteAsync(new ElementReference("lat"));
        await clipboard.FocusUnlessMovedOnAsync(new ElementReference("lat"), new ElementReference("paste"));
        return (await clipboard.CanReadAsync(), await clipboard.ReadAsync());
    }

    [Test]
    public async Task The_Page_Is_Asked_By_Its_Functions_On_One_Import()
    {
        var calls = new List<string>();
        var js = new ScriptedJs((identifier, args) =>
        {
            calls.Add($"{identifier}({string.Join(", ", args.Select(a => a is ElementReference e ? e.Id : a))})");
            return identifier switch { "canReadText" => true, "readText" => "54.3 10.1", _ => null };
        });

        var (canRead, text) = await UseAllAsync(new ClipboardReader(js.Runtime, _log));

        await Assert.That(canRead).IsTrue();
        await Assert.That(text).IsEqualTo("54.3 10.1");
        await Assert.That(string.Join(" ", calls)).IsEqualTo(
            "import(./js/platform/clipboard.js) replaceOnPaste(lat) focusUnlessMovedOn(lat, paste) canReadText() readText()");
    }

    [Test]
    [Arguments("import")]
    [Arguments("function")]
    public async Task A_Browser_That_Fails_Is_Logged_And_Has_Nothing_To_Paste(string what)
    {
        var js = new ScriptedJs((identifier, _) =>
            what == "import" || identifier != "import" ? throw new JSException("not here") : null);

        var (canRead, text) = await UseAllAsync(new ClipboardReader(js.Runtime, _log));

        await Assert.That(canRead).IsFalse();
        await Assert.That(text).IsNull();
        await Assert.That(_log.Entries.Count).IsEqualTo(4);
        await Assert.That(_log.Entries.All(e => e.Level == LogLevel.Warning)).IsTrue();
    }

    [Test]
    public async Task A_Page_That_Is_Leaving_Is_No_Failure()
    {
        var js = new ScriptedJs((_, _) => throw new JSDisconnectedException("gone"));

        var (canRead, text) = await UseAllAsync(new ClipboardReader(js.Runtime, _log));

        await Assert.That(canRead).IsFalse();
        await Assert.That(text).IsNull();
        await Assert.That(_log.Entries).IsEmpty();
    }
}
