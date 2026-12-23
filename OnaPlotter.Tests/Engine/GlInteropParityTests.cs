using System.Text.Json;
using System.Text.RegularExpressions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// Cross-language contracts of Engine A, checked from the C# side:
/// <list type="bullet">
///   <item>every <c>[JSImport(name, "gl")]</c> in <c>GlBridge.cs</c> is an
///   <c>export function</c> of <c>js/gl/glInterop.js</c> and the other way
///   round, and every <c>[JSExport]</c> is called by the renderer
///   (<c>net.Name(</c>) and the other way round (the file is read as text:
///   the test project never references GlBridge.cs);</item>
///   <item>the numbers both sides share: texture formats and filters, the
///   slot count, the colour matrix length and identity, the texture units;
///   and every batch reaching the renderer with its slot;</item>
///   <item>the camera-matrix fixture <c>glCamera.test.mjs</c> checks the
///   renderer against holds <see cref="MapCamera.WriteWorldToClip"/>'s
///   values (regenerate with <c>ONA_WRITE_FIXTURES=1</c>).</item>
/// </list>
/// </summary>
public class GlInteropParityTests
{
    private static string Root => RenderPartsTests.RepoRoot();

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Root, .. parts]));

    [Test]
    public async Task Every_JSImport_Is_A_Renderer_Export_And_Back()
    {
        var bridge = Read("OnaPlotter", "Engine", "Interop", "GlBridge.cs");
        var interop = Read("OnaPlotter", "wwwroot", "js", "gl", "glInterop.js");

        var imports = Regex.Matches(bridge, @"\[JSImport\(""(\w+)"", ModuleName\)\]").Select(m => m.Groups[1].Value).ToHashSet();
        var exports = Regex.Matches(interop, @"export (?:async )?function (\w+)").Select(m => m.Groups[1].Value).ToHashSet();

        await Assert.That(imports.Count).IsGreaterThan(20);
        await Assert.That(imports.Except(exports)).IsEmpty();
        await Assert.That(exports.Except(imports)).IsEmpty();
    }

    [Test]
    public async Task Every_JSExport_Is_Called_By_The_Renderer_And_Back()
    {
        var bridge = Read("OnaPlotter", "Engine", "Interop", "GlBridge.cs");
        var js = string.Join("\n", Directory.GetFiles(Path.Combine(Root, "OnaPlotter", "wwwroot", "js", "gl"), "*.js").Select(File.ReadAllText));

        var exported = Regex.Matches(bridge, @"\[JSExport\]\s+public static \w+ (\w+)\(").Select(m => m.Groups[1].Value).ToHashSet();
        var called = Regex.Matches(js, @"\bnet\.(\w+)\(").Select(m => m.Groups[1].Value).ToHashSet();

        await Assert.That(exported.Count).IsGreaterThan(10);
        await Assert.That(exported.Except(called)).IsEmpty();
        await Assert.That(called.Except(exported)).IsEmpty();
    }

    // Top-level commas + 1 in an argument or parameter list (0 when empty).
    private static int Arity(string list)
    {
        if (string.IsNullOrWhiteSpace(list)) return 0;
        int depth = 0, n = 1;
        foreach (char c in list)
        {
            if (c is '(' or '[' or '{' or '<') depth++;
            else if (c is ')' or ']' or '}' or '>') depth--;
            else if (c == ',' && depth == 0) n++;
        }
        return n;
    }

    // The argument list of the call whose '(' is at `open`.
    private static string Arguments(string text, int open)
    {
        int depth = 0;
        for (int i = open; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return text[(open + 1)..i];
        }
        throw new InvalidOperationException("unbalanced call at " + open);
    }

    [Test]
    public async Task Every_JSImport_Takes_As_Many_Arguments_As_Its_Export()
    {
        var bridge = Read("OnaPlotter", "Engine", "Interop", "GlBridge.cs");
        var interop = Read("OnaPlotter", "wwwroot", "js", "gl", "glInterop.js");

        var imports = Regex.Matches(bridge, @"\[JSImport\(""(\w+)"", ModuleName\)\]\s+private static partial [\w<>?]+ \w+\((.*?)\);", RegexOptions.Singleline)
            .ToDictionary(m => m.Groups[1].Value, m => Arity(m.Groups[2].Value));
        var exports = Regex.Matches(interop, @"export (?:async )?function (\w+)\(([^)]*)\)")
            .ToDictionary(m => m.Groups[1].Value, m => Arity(m.Groups[2].Value));

        await Assert.That(imports.Count).IsEqualTo(exports.Count);
        foreach (var (name, arity) in imports)
            await Assert.That(exports[name]).IsEqualTo(arity).Because(name);
    }

    [Test]
    public async Task Every_Renderer_Call_Of_A_JSExport_Passes_Its_Arguments()
    {
        var bridge = Read("OnaPlotter", "Engine", "Interop", "GlBridge.cs");
        var dir = Path.Combine(Root, "OnaPlotter", "wwwroot", "js", "gl");

        var exported = Regex.Matches(bridge, @"\[JSExport\]\s+public static \w+ (\w+)\(([^)]*)\)")
            .ToDictionary(m => m.Groups[1].Value, m => Arity(m.Groups[2].Value));
        int calls = 0;
        foreach (var file in Directory.GetFiles(dir, "*.js"))
        {
            string js = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(js, @"\bnet\.(\w+)\("))
            {
                int args = Arity(Arguments(js, m.Index + m.Length - 1));
                await Assert.That(args).IsEqualTo(exported[m.Groups[1].Value]).Because($"{Path.GetFileName(file)}: net.{m.Groups[1].Value}");
                calls++;
            }
        }
        await Assert.That(calls).IsGreaterThanOrEqualTo(exported.Count);
    }

    [Test]
    public async Task The_Renderer_Finds_GlExports_Where_The_Assembly_Puts_It()
    {
        var bridge = Read("OnaPlotter", "Engine", "Interop", "GlBridge.cs");
        var interop = Read("OnaPlotter", "wwwroot", "js", "gl", "glInterop.js");

        string ns = Regex.Match(bridge, @"^namespace ([\w.]+);", RegexOptions.Multiline).Groups[1].Value;
        string cls = Regex.Match(bridge, @"public static partial class (\w+)\s*\{\s*internal static IGlRendererEvents").Groups[1].Value;
        var path = Regex.Match(interop, @"ASSEMBLY_EXPORTS_PATH = \[([^\]]*)\]").Groups[1].Value
            .Split(',').Select(p => p.Trim().Trim('\'')).ToArray();
        string assembly = Regex.Match(bridge, @"ConnectJs\(""([\w.]+)""\)").Groups[1].Value;

        await Assert.That(cls).IsEqualTo("GlExports");
        await Assert.That(string.Join(".", path)).IsEqualTo($"{ns}.{cls}");
        await Assert.That(assembly).IsEqualTo(typeof(MapCamera).Assembly.GetName().Name + ".dll");
    }

    private static int JsConst(string js, string name) =>
        int.Parse(Regex.Match(js, $@"export const {name} = (-?\d+);").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);

    [Test]
    public async Task The_Texture_Formats_And_Filters_Are_The_Same_Numbers_In_Both()
    {
        var js = Read("OnaPlotter", "wwwroot", "js", "gl", "glTextures.js");

        await Assert.That(JsConst(js, "FORMAT_RGBA8")).IsEqualTo((int)TextureFormat.Rgba8);
        await Assert.That(JsConst(js, "FORMAT_R8")).IsEqualTo((int)TextureFormat.R8);
        await Assert.That(JsConst(js, "FILTER_NEAREST")).IsEqualTo((int)TextureFilter.Nearest);
        await Assert.That(JsConst(js, "FILTER_LINEAR")).IsEqualTo((int)TextureFilter.Linear);
        // Every C# value has its JS name (a new format must be added to both).
        await Assert.That(Enum.GetValues<TextureFormat>().Length).IsEqualTo(Regex.Matches(js, @"export const FORMAT_\w+ =").Count);
        await Assert.That(Enum.GetValues<TextureFilter>().Length).IsEqualTo(Regex.Matches(js, @"export const FILTER_\w+ =").Count);
    }

    [Test]
    public async Task The_Slots_And_The_Colour_Matrix_Layout_Are_The_Same_In_Both()
    {
        var js = Read("OnaPlotter", "wwwroot", "js", "gl", "glColorMatrix.js");
        var slots = Enum.GetValues<SceneSlot>();

        await Assert.That(JsConst(js, "SLOT_COUNT")).IsEqualTo(slots.Length);
        for (int i = 0; i < slots.Length; i++) await Assert.That((int)slots[i]).IsEqualTo(i);
        await Assert.That(JsConst(js, "MATRIX_LENGTH")).IsEqualTo(ColorMatrixLayout.Length);
        await Assert.That(JsConst(js, "MAX_STAGES")).IsEqualTo(ColorMatrixLayout.MaxStages);
        var identity = Regex.Match(js, @"const IDENTITY = Object\.freeze\(\[([^\]]*)\]\)").Groups[1].Value
            .Split(',').Select(v => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        await Assert.That(identity).IsEquivalentTo(ColorMatrixLayout.Identity.ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Texture_Units_Are_Distinct_And_Created_Textures_Come_After_The_Atlases_And_Tiles()
    {
        // Contract §4.5: 0 sprite atlas, 1 tile pages, 2 label atlas, 3 up
        // created textures.
        var js = Read("OnaPlotter", "wwwroot", "js", "gl", "glPrograms.js");
        int[] units = [JsConst(js, "UNIT_ATLAS"), JsConst(js, "UNIT_TILES"), JsConst(js, "UNIT_GLYPHS"), JsConst(js, "UNIT_TEXTURES")];

        await Assert.That(units).IsEquivalentTo([0, 1, 2, 3], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // The quad texture values both sides read the same way.
        await Assert.That(JsConst(js, "ATLAS_TEXTURE")).IsEqualTo(QuadRecord.AtlasTexture);
        await Assert.That(JsConst(js, "GLYPH_TEXTURE")).IsEqualTo(QuadRecord.GlyphTexture);
        await Assert.That(JsConst(js, "FIRST_CREATED_TEXTURE")).IsEqualTo(QuadRecord.FirstCreatedTexture);
        await Assert.That(QuadRecord.CreatedTexture(1)).IsEqualTo(QuadRecord.FirstCreatedTexture);
    }

    [Test]
    public async Task Every_Batch_Reaches_The_Renderer_With_Its_Slot()
    {
        var bridge = new FakeGlBridge();
        var host = new GlEngineHost(bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
            new RecordingLogger<GlInteropParityTests>(), 0, 20, gridPhaseMs: 0);
        host.Mount("map");
        var track = host.Scene.Create(SceneSlot.Tracks, BatchKind.Lines);
        var radar = host.Scene.Create(SceneSlot.RadarSweep, BatchKind.TexturedQuads);
        host.Scene.Set(track, default, new float[LineRecord.Floats]);
        host.Scene.Set(radar, default, new float[QuadRecord.Floats]);
        host.RequestFrame();

        bridge.Frame();

        await Assert.That(bridge.Batches[track.Value].Slot).IsEqualTo(SceneSlot.Tracks);
        await Assert.That(bridge.Batches[radar.Value].Slot).IsEqualTo(SceneSlot.RadarSweep);
        host.Dispose();
    }

    [Test]
    public async Task No_Source_File_Uses_Unsafe_Code()
    {
        // The engine works on spans and MemoryMarshal; unsafe code would
        // need AllowUnsafeBlocks and gets none of the bounds checks.
        var offenders = Directory.GetFiles(Path.Combine(Root, "OnaPlotter"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => Regex.IsMatch(Regex.Replace(File.ReadAllText(f), @"//[^\n]*|/\*.*?\*/", "", RegexOptions.Singleline),
                @"\bunsafe\b|\bfixed\s*\(|\w\*\s*\w+\s*=\s*stackalloc"))
            .Select(f => Path.GetRelativePath(Root, f))
            .ToArray();

        await Assert.That(offenders).IsEmpty();
    }

    // Cameras and origins spanning north-up and rotated, low and high
    // zoom, world copies east and west, a tablet and a phone viewport.
    private static IEnumerable<(double CenterX, double CenterY, double Zoom, double Bearing, double W, double H, double Ox, double Oy)> Cases()
    {
        yield return (0.5, 0.5, 0, 0, 256, 256, 0.5, 0.5);
        yield return (0.528222222, 0.3214, 13, 0, 1024, 768, 0.5281, 0.3213);
        yield return (0.528222222, 0.3214, 18.37, 37.5, 2732, 2048, 0.52822, 0.32141);
        yield return (1.002, 0.41, 9.5, 270, 390, 844, 0.999, 0.4);
        yield return (-0.998, 0.6, 4.25, 181, 1920, 1080, -1.01, 0.61);
        yield return (0.123456789012, 0.87654321, 22, 359.99, 800, 600, 0.12345678, 0.8765432);
    }

    private static string FixturePath => Path.Combine(Root, "OnaPlotter", "wwwroot", "js", "__tests__", "fixtures", "cameraParity.json");

    private static string BuildFixture()
    {
        var cases = new List<object>();
        var export = new double[CameraExport.Length];
        var matrix = new double[16];
        foreach (var c in Cases())
        {
            var cam = new MapCamera(c.W, c.H, maxZoom: 24);
            cam.JumpTo(new WorldPoint(c.CenterX, c.CenterY), c.Zoom, c.Bearing);
            cam.WriteExport(export);
            cam.WriteWorldToClip(matrix, new WorldPoint(c.Ox, c.Oy));
            cases.Add(new { camera = export.ToArray(), origin = new[] { c.Ox, c.Oy }, matrix = matrix.ToArray() });
        }
        return JsonSerializer.Serialize(new { tolerance = 1e-12, cases }, new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    [Test]
    public async Task The_Camera_Fixture_Holds_WriteWorldToClips_Values()
    {
        string expected = BuildFixture();
        if (Environment.GetEnvironmentVariable("ONA_WRITE_FIXTURES") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FixturePath)!);
            await File.WriteAllTextAsync(FixturePath, expected);
        }

        await Assert.That(await File.ReadAllTextAsync(FixturePath)).IsEqualTo(expected);
    }
}
