using System.Text.RegularExpressions;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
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
    private static string Module(string name) => RepoFiles.Read("OnaPlotter", "wwwroot", "js", "gl", name);

    [Test]
    [Arguments("GlKeyboard", "glKeyboard.js", new[] { "attach", "detach" })]
    [Arguments("GlPageOverlay", "glPageOverlay.js", new[] { "coveredAt", "vibrate" })]
    [Arguments("GlPageVisibility", "glVisibility.js", new[] { "watch", "unwatch" })]
    [Arguments("GlRangeScale", "glRangeScale.js", new[] { "mount", "update", "show", "linger", "setHidden", "unmount" })]
    [Arguments("GlPopupFrame", "glPopup.js", new[] { "watch", "place", "readHud", "unwatch" })]
    [Arguments("GlEditCursor", "glEditCursor.js", new[] { "setCrosshair" })]
    public async Task Every_JSImport_Is_A_Module_Export_And_Back(
        string type, string module, string[] expected)
    {
        var cs = RepoFiles.Read("OnaPlotter", "Engine", "Interop", $"{type}.cs");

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
