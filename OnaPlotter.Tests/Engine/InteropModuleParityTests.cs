using System.Text.RegularExpressions;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// The small interop classes in <c>Engine/Interop</c> against their
/// <c>js/gl</c> modules, read as text (the test project never references the
/// browser-only classes): every <c>[JSImport]</c> is an export of the module
/// and back, the module path names the file, and the values both sides know
/// are the same.
/// </summary>
public class InteropModuleParityTests
{
    private static string Root => RenderPartsTests.RepoRoot();

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Root, .. parts]));

    private static string Module(string name) => Read("OnaPlotter", "wwwroot", "js", "gl", name);

    // A file may hold several classes: one class's part of it.
    private static string ClassPart(string cs, string name)
    {
        int start = cs.IndexOf($"partial class {name}", StringComparison.Ordinal);
        int next = cs.IndexOf("partial class ", start + 1, StringComparison.Ordinal);
        return next < 0 ? cs[start..] : cs[start..next];
    }

    [Test]
    [Arguments("GlKeyboard.cs", "GlKeyboard", "glKeyboard.js", new[] { "attach", "detach" })]
    [Arguments("GlKeyboard.cs", "GlPageOverlay", "glPageOverlay.js", new[] { "coveredAt", "vibrate" })]
    [Arguments("GlKeyboard.cs", "GlPageVisibility", "glVisibility.js", new[] { "watch", "unwatch" })]
    [Arguments("GlRangeScale.cs", "GlRangeScale", "glRangeScale.js", new[] { "mount", "update", "show", "linger", "setHidden", "unmount" })]
    [Arguments("GlPopupFrame.cs", "GlPopupFrame", "glPopup.js", new[] { "watch", "place", "readHud", "unwatch" })]
    [Arguments("GlEditCursor.cs", "GlEditCursor", "glEditCursor.js", new[] { "setCrosshair" })]
    public async Task Every_JSImport_Is_A_Module_Export_And_Back(
        string file, string cls, string module, string[] expected)
    {
        var cs = ClassPart(Read("OnaPlotter", "Engine", "Interop", file), cls);

        var imports = Regex.Matches(cs, @"\[JSImport\(""(\w+)"", ModuleName\)\]").Select(m => m.Groups[1].Value).ToHashSet();
        // keyAction is the pure part the node test reads, not C#'s.
        var exports = Regex.Matches(Module(module), @"export function (\w+)").Select(m => m.Groups[1].Value)
            .Where(n => n != "keyAction").ToHashSet();

        await Assert.That(imports).IsEquivalentTo(expected);
        await Assert.That(exports.SetEquals(imports)).IsTrue();
        string path = Regex.Match(cs, @"ModulePath = ""\./([\w/.]+)""").Groups[1].Value;
        await Assert.That(path).IsEqualTo($"js/gl/{module}");
    }

    [Test]
    public async Task The_Popups_Side_Bits_Are_The_Ones_The_Module_Reads()
    {
        var js = Module("glPopup.js");

        await Assert.That(js).Contains($"const BELOW = {(int)PopupSide.Below};");
        await Assert.That(js).Contains($"const TIP_HIDDEN = {(int)PopupSide.TipHidden};");
    }

    [Test]
    public async Task The_Arrows_Are_Named_Alike()
    {
        var js = Module("glKeyboard.js");

        foreach (var arrow in new[] { KeyboardLayer.ArrowUp, KeyboardLayer.ArrowDown, KeyboardLayer.ArrowLeft, KeyboardLayer.ArrowRight })
            await Assert.That(js).Contains($"'{arrow}'");
    }
}
