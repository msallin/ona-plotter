using System.Text.RegularExpressions;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <c>GlKeyboard.cs</c> against <c>js/gl/glKeyboard.js</c>, read as text
/// (the test project never references the browser-only class): every
/// <c>[JSImport]</c> is an export of the module and back, the module path
/// names the file, the arrow names C# matches are the ones JS sends, and the
/// service worker keeps the module (and the filters it imports at their own
/// URL) for an offline start.
/// </summary>
public class GlKeyboardParityTests
{
    private static string Root => RenderPartsTests.RepoRoot();

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Root, .. parts]));

    // GlKeyboard.cs holds both page classes: each one's part of the file.
    private static string ClassPart(string cs, string name)
    {
        int start = cs.IndexOf($"partial class {name}", StringComparison.Ordinal);
        int next = cs.IndexOf("partial class ", start + 1, StringComparison.Ordinal);
        return next < 0 ? cs[start..] : cs[start..next];
    }

    [Test]
    [Arguments("GlKeyboard", "glKeyboard.js", new[] { "attach", "detach" })]
    [Arguments("GlPageOverlay", "glPageOverlay.js", new[] { "coveredAt", "vibrate" })]
    [Arguments("GlPageVisibility", "glVisibility.js", new[] { "watch", "unwatch" })]
    public async Task Every_JSImport_Is_A_Module_Export_And_Back(string cls, string module, string[] expected)
    {
        var cs = ClassPart(Read("OnaPlotter", "Engine", "Interop", "GlKeyboard.cs"), cls);
        var js = Read("OnaPlotter", "wwwroot", "js", "gl", module);

        var imports = Regex.Matches(cs, @"\[JSImport\(""(\w+)"", ModuleName\)\]").Select(m => m.Groups[1].Value).ToHashSet();
        // keyAction is the pure part the node test reads, not C#'s.
        var exports = Regex.Matches(js, @"export function (\w+)").Select(m => m.Groups[1].Value)
            .Where(n => n != "keyAction").ToHashSet();

        await Assert.That(imports).IsEquivalentTo(expected);
        await Assert.That(exports.SetEquals(imports)).IsTrue();
        string path = Regex.Match(cs, @"ModulePath = ""\./([\w/.]+)""").Groups[1].Value;
        await Assert.That(path).IsEqualTo($"js/gl/{module}");
        await Assert.That(File.Exists(Path.Combine(Root, "OnaPlotter", "wwwroot", path))).IsTrue();
    }

    [Test]
    public async Task The_Range_Scale_Chips_JSImports_Are_Its_Module_Exports_And_The_Worker_Keeps_It()
    {
        var cs = Read("OnaPlotter", "Engine", "Interop", "GlRangeScale.cs");
        var js = Read("OnaPlotter", "wwwroot", "js", "gl", "glRangeScale.js");
        var sw = Read("OnaPlotter", "wwwroot", "service-worker.js");

        var imports = Regex.Matches(cs, @"\[JSImport\(""(\w+)"", ModuleName\)\]").Select(m => m.Groups[1].Value).ToHashSet();
        var exports = Regex.Matches(js, @"export function (\w+)").Select(m => m.Groups[1].Value).ToHashSet();

        await Assert.That(imports).IsEquivalentTo(new[] { "mount", "update", "show", "linger", "setHidden", "unmount" });
        await Assert.That(exports.SetEquals(imports)).IsTrue();
        string path = Regex.Match(cs, @"ModulePath = ""\./([\w/.]+)""").Groups[1].Value;
        await Assert.That(path).IsEqualTo("js/gl/glRangeScale.js");
        await Assert.That(sw).Contains("new URL('js/gl/glRangeScale.js', SCOPE)");
    }

    [Test]
    public async Task The_Popup_Frames_JSImports_Are_Its_Module_Exports_And_The_Worker_Keeps_It()
    {
        var cs = Read("OnaPlotter", "Engine", "Interop", "GlPopupFrame.cs");
        var js = Read("OnaPlotter", "wwwroot", "js", "gl", "glPopup.js");
        var sw = Read("OnaPlotter", "wwwroot", "service-worker.js");

        var imports = Regex.Matches(cs, @"\[JSImport\(""(\w+)"", ModuleName\)\]").Select(m => m.Groups[1].Value).ToHashSet();
        var exports = Regex.Matches(js, @"export function (\w+)").Select(m => m.Groups[1].Value).ToHashSet();

        await Assert.That(imports).IsEquivalentTo(new[] { "watch", "place", "readHud", "unwatch" });
        await Assert.That(exports.SetEquals(imports)).IsTrue();
        string path = Regex.Match(cs, @"ModulePath = ""\./([\w/.]+)""").Groups[1].Value;
        await Assert.That(path).IsEqualTo("js/gl/glPopup.js");
        await Assert.That(sw).Contains("new URL('js/gl/glPopup.js', SCOPE)");
        // The side bits C# sends are the ones the module reads.
        await Assert.That(js).Contains($"const BELOW = {(int)OnaPlotter.Engine.Map.PopupSide.Below};");
        await Assert.That(js).Contains($"const TIP_HIDDEN = {(int)OnaPlotter.Engine.Map.PopupSide.TipHidden};");
    }

    [Test]
    public async Task The_Measuring_Cursors_JSImport_Is_Its_Module_Export_And_The_Worker_Keeps_The_Module()
    {
        var cs = Read("OnaPlotter", "Engine", "Interop", "GlEditCursor.cs");
        var js = Read("OnaPlotter", "wwwroot", "js", "gl", "glEditCursor.js");
        var sw = Read("OnaPlotter", "wwwroot", "service-worker.js");

        var imports = Regex.Matches(cs, @"\[JSImport\(""(\w+)"", ModuleName\)\]").Select(m => m.Groups[1].Value).ToHashSet();
        var exports = Regex.Matches(js, @"export function (\w+)").Select(m => m.Groups[1].Value).ToHashSet();

        await Assert.That(imports).IsEquivalentTo(new[] { "setCrosshair" });
        await Assert.That(exports.SetEquals(imports)).IsTrue();
        string path = Regex.Match(cs, @"ModulePath = ""\./([\w/.]+)""").Groups[1].Value;
        await Assert.That(path).IsEqualTo("js/gl/glEditCursor.js");
        await Assert.That(sw).Contains("new URL('js/gl/glEditCursor.js', SCOPE)");
    }

    [Test]
    public async Task The_Arrows_Are_Named_Alike_And_The_Worker_Keeps_The_Module()
    {
        var js = Read("OnaPlotter", "wwwroot", "js", "gl", "glKeyboard.js");
        var sw = Read("OnaPlotter", "wwwroot", "service-worker.js");

        foreach (var arrow in new[] { OnaPlotter.Engine.Facades.KeyboardLayer.ArrowUp, OnaPlotter.Engine.Facades.KeyboardLayer.ArrowDown,
                     OnaPlotter.Engine.Facades.KeyboardLayer.ArrowLeft, OnaPlotter.Engine.Facades.KeyboardLayer.ArrowRight })
            await Assert.That(js).Contains($"'{arrow}'");
        await Assert.That(sw).Contains("new URL('js/gl/glKeyboard.js', SCOPE)");
        await Assert.That(sw).Contains("new URL('js/gl/glPageOverlay.js', SCOPE)");
        await Assert.That(sw).Contains("new URL('js/gl/glVisibility.js', SCOPE)");
        await Assert.That(sw).Contains("new URL('js/keyboardShortcuts.js', SCOPE)");
    }
}
