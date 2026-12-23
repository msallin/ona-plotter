using System.Text.RegularExpressions;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the name contract between the C# map wrappers and the JS engine
/// modules they call, so a renamed or missing export fails here rather
/// than as "X is not a function" in the helm's browser:
/// <list type="bullet">
///   <item><description>every JS function the Leaflet surfaces call
///     (<c>Services/Js/Map*.cs</c>, the Leaflet session, the JS radar
///     host) is exported by <c>leafletInterop.js</c>;</description></item>
///   <item><description>every function <c>HistoryMapJs</c> calls is
///     exported by <c>historyMapLayer.js</c>;</description></item>
///   <item><description>a MapLibre mux (<c>js/ml/mlInterop.js</c>), once
///     it exists, exports exactly the names <c>leafletInterop.js</c>
///     exports, so the same wrappers run against either module.</description></item>
/// </list>
/// Also the gate for the engine seam: no Razor file imports a map module
/// or calls one through a raw module reference; pages go through
/// <c>MapSurfaces</c> / <c>IHistoryMapJs</c>.
/// </summary>
public class MapEngineExportParityTests
{
    private static string Root => Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "OnaPlotter");

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Root, .. parts]));

    // JS export names in the forms the modules use.
    //   export function setFollow(on) {          -> setFollow
    //   export async function initMap(...)       -> initMap
    //   export const clearMeasure = () => ...    -> clearMeasure
    //   export { setAnchor, disableRadarOverlay as stopRadarOverlay } from './x.js';
    //                                            -> setAnchor, stopRadarOverlay
    private static readonly Regex ExportDecl = new(
        @"export\s+(?:async\s+)?(?:function\s*\*?|const|let|var|class)\s+(?<name>[A-Za-z_$][\w$]*)");
    private static readonly Regex ExportList = new(@"export\s*\{(?<list>[^}]*)\}");

    // Comments are stripped first so a commented-out export cannot hide
    // a missing one. Line comments only count after whitespace or at the
    // start of a line, so "https://..." inside a string survives.
    private static readonly Regex JsComment = new(@"/\*[\s\S]*?\*/|(?<=^|\s)//[^\n]*", RegexOptions.Multiline);

    internal static HashSet<string> JsExports(string source)
    {
        source = JsComment.Replace(source, "");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in ExportDecl.Matches(source)) names.Add(m.Groups["name"].Value);
        foreach (Match m in ExportList.Matches(source))
        {
            foreach (var item in m.Groups["list"].Value.Split(','))
            {
                var parts = item.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;
                names.Add(parts.Length >= 3 && parts[^2] == "as" ? parts[^1] : parts[0]);
            }
        }
        return names;
    }

    // JS function names a C# wrapper passes to an Invoke*Async call: every
    // identifier-shaped string literal inside the call's parentheses (which
    // may span lines), skipping the import verb.
    //   => _js.InvokeVoidAsync(zoomIn ? "zoomIn" : "zoomOut");  -> zoomIn, zoomOut
    //   => _js.InvokeAsync<double[]?>(null, "getMapCenter");     -> getMapCenter
    // A name held in a variable or constant is not seen; the wrappers pass
    // literals, and Scrapers_See_The_Known_Shapes pins the forms.
    private static readonly Regex InvokeStart = new(@"\.Invoke(?:Void)?(?:Quiet)?Async\b(?:<[^()]*>)?\s*\(");
    private static readonly Regex Literal = new("\"(?<name>[A-Za-z_$][\\w$]*)\"");

    internal static HashSet<string> CalledNames(IEnumerable<string> sources)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            foreach (Match start in InvokeStart.Matches(source))
            {
                int depth = 1, i = start.Index + start.Length;
                while (i < source.Length && depth > 0)
                {
                    if (source[i] == '(') depth++;
                    else if (source[i] == ')') depth--;
                    i++;
                }
                foreach (Match lit in Literal.Matches(source[(start.Index + start.Length)..i]))
                    if (lit.Groups["name"].Value != "import") names.Add(lit.Groups["name"].Value);
            }
        }
        return names;
    }

    private static IEnumerable<string> LeafletWrapperSources()
    {
        var dir = Path.Combine(Root, "Services", "Js");
        foreach (var file in Directory.GetFiles(dir, "Map*Js.cs")) yield return File.ReadAllText(file);
        yield return Read("Services", "Js", "LeafletMapEngineSession.cs");
        yield return Read("Services", "Radar", "JsRadarOverlayHost.cs");
    }

    [Test]
    public async Task Scrapers_See_The_Known_Shapes()
    {
        var exports = JsExports("""
            export function a(x) {}
            export async function b() {}
            export const c = () => 1;
            export { d, e as f } from './m.js';
            export {
                g,
                h as i,
            } from './n.js';
            // export function commentedOut() {}
            /* export function blockCommented() {} */
            const url = 'https://example.org'; export function j() {}
            """);
        var called = CalledNames(["=> _js.InvokeVoidAsync(on ? \"zoomIn\" : \"zoomOut\", 1);",
            "await JS.InvokeAsync<IJSObjectReference>(\"import\", path);",
            "_js.InvokeAsync<double[]?>(null, \"getMapCenter\")",
            "await _module.InvokeVoidAsync(\n    \"initMap\", Lat(x), y);\nvar other = \"notACall\";"]);

        await Assert.That(exports.Order().ToArray()).IsEquivalentTo(new[] { "a", "b", "c", "d", "f", "g", "i", "j" });
        await Assert.That(called.Order().ToArray()).IsEquivalentTo(new[] { "getMapCenter", "initMap", "zoomIn", "zoomOut" });
    }

    [Test]
    public async Task Every_Function_The_Leaflet_Surfaces_Call_Is_Exported_By_leafletInterop()
    {
        var exports = JsExports(Read("wwwroot", "js", "leafletInterop.js"));
        var called = CalledNames(LeafletWrapperSources());

        await Assert.That(called.Count).IsGreaterThan(60).Because("sanity: the scraper found the wrappers' calls");
        var missing = called.Where(n => !exports.Contains(n)).Order().ToArray();
        await Assert.That(string.Join(", ", missing)).IsEqualTo("")
            .Because("C# calls these but leafletInterop.js does not export them");
    }

    [Test]
    public async Task Every_Function_HistoryMapJs_Calls_Is_Exported_By_historyMapLayer()
    {
        var exports = JsExports(Read("wwwroot", "js", "historyMapLayer.js"));
        var called = CalledNames([Read("Services", "Js", "HistoryMapJs.cs")]);

        await Assert.That(called.Count).IsGreaterThan(8);
        var missing = called.Where(n => !exports.Contains(n)).Order().ToArray();
        await Assert.That(string.Join(", ", missing)).IsEqualTo("");
    }

    [Test]
    public async Task Both_Leaflet_Maps_Export_The_Bench_Scene()
    {
        // One LeafletBenchJs drives the History map and the chart page.
        var called = CalledNames([Read("Services", "Js", "LeafletBenchJs.cs")]);
        await Assert.That(called).IsEquivalentTo(new[] { "benchSetBearing", "benchSetIcons", "benchSetLabels", "benchSetTrack" });
        foreach (var module in new[] { "historyMapLayer.js", "leafletInterop.js" })
        {
            var exports = JsExports(Read("wwwroot", "js", module));
            var missing = called.Where(n => !exports.Contains(n)).Order().ToArray();
            await Assert.That(string.Join(", ", missing)).IsEqualTo("").Because($"{module} must export the bench scene");
        }
    }

    [Test]
    public async Task Every_Function_BenchJs_Calls_Is_Exported_By_bench_js()
    {
        var exports = JsExports(Read("wwwroot", "js", "bench.js"));
        var called = CalledNames([Read("Services", "Bench", "IBenchJs.cs")]);

        await Assert.That(called.Count).IsGreaterThan(15).Because("sanity: the scraper found the wrapper's calls");
        var missing = called.Where(n => !exports.Contains(n)).Order().ToArray();
        await Assert.That(string.Join(", ", missing)).IsEqualTo("");
    }

    [Test]
    public async Task MapLibre_Mux_Exports_Exactly_The_Leaflet_Mux_Names()
    {
        var ml = Path.Combine(Root, "wwwroot", "js", "ml", "mlInterop.js");
        // Until the MapLibre engine lands there is nothing to compare;
        // the set equality applies from its first commit.
        if (!File.Exists(ml)) return;

        var leaflet = JsExports(Read("wwwroot", "js", "leafletInterop.js"));
        var maplibre = JsExports(File.ReadAllText(ml));

        await Assert.That(string.Join(", ", leaflet.Except(maplibre).Order())).IsEqualTo("");
        await Assert.That(string.Join(", ", maplibre.Except(leaflet).Order())).IsEqualTo("");
    }

    // A Razor page that imports a map module or calls one through a raw
    // reference bypasses the engine seam (and its teardown).
    //   JS.InvokeAsync<IJSObjectReference>("import", "./js/leafletInterop.js")
    //   await module.InvokeVoidQuietAsync("clearActiveRoute");
    private static readonly Regex RawMapModuleUse = new(
        @"""\./js/(?:leafletInterop|historyMapLayer)\.js""|\b(?:LeafletMapEngineSession|HistoryMapJs)\.ModulePath\b|\bmodule\s*\.\s*(?:Invoke\w*|Dispose\w*)\s*\(");

    [Test]
    public async Task No_Razor_File_Uses_A_Map_Module_Directly()
    {
        var components = Path.Combine(Root, "Components");
        var offenders = Directory.GetFiles(components, "*.razor", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(components, "*.razor.cs", SearchOption.AllDirectories))
            .SelectMany(f => File.ReadAllLines(f)
                .Select((line, i) => (f, line, i))
                .Where(x => RawMapModuleUse.IsMatch(x.line))
                .Select(x => $"{Path.GetRelativePath(components, x.f)}:{x.i + 1}: {x.line.Trim()}"))
            .ToArray();

        await Assert.That(string.Join("\n", offenders)).IsEqualTo("");
    }

    [Test]
    public async Task Error_UI_Offers_A_Full_Load_Of_The_Chart_On_Leaflet()
    {
        // Rollback on a PWA with no URL bar: the error bar links to the
        // chart with the Leaflet override, as a full page load (a target
        // keeps Blazor's router from intercepting it).
        var html = Read("wwwroot", "index.html");
        var errorUi = Regex.Match(html, @"<div id=""blazor-error-ui"">[\s\S]*?</div>").Value;

        await Assert.That(errorUi).Contains("href=\"./map?mapEngine=leaflet&amp;rollback=1\"");
        await Assert.That(errorUi).Contains("target=\"_top\"");
        // The link as the browser resolves it (&amp; -> &) is a rollback.
        await Assert.That(OnaPlotter.Services.Js.MapEngine.FromQuery("https://boat.local/map?mapEngine=leaflet&rollback=1"))
            .IsEqualTo(new OnaPlotter.Services.Js.MapEngineOverride(OnaPlotter.Services.Js.MapEngineKind.Leaflet, Rollback: true));
    }

    [Test]
    public async Task Gate_Pattern_Catches_The_Raw_Forms()
    {
        await Assert.That(RawMapModuleUse.IsMatch("module = await JS.InvokeAsync<IJSObjectReference>(\"import\", \"./js/leafletInterop.js\");")).IsTrue();
        await Assert.That(RawMapModuleUse.IsMatch("await module.InvokeVoidQuietAsync(\"dispose\");")).IsTrue();
        await Assert.That(RawMapModuleUse.IsMatch("await module.DisposeQuietlyAsync();")).IsTrue();
        await Assert.That(RawMapModuleUse.IsMatch("x = await JS.InvokeAsync<IJSObjectReference>(\"import\", HistoryMapJs.ModulePath);")).IsTrue();
        await Assert.That(RawMapModuleUse.IsMatch("await visibilityEdgesModule.DisposeQuietlyAsync();")).IsFalse();
        await Assert.That(RawMapModuleUse.IsMatch("// leafletInterop.js routes data-ona-colregs clicks")).IsFalse();
    }

    [Test]
    public async Task Camera_Contract_States_The_Same_Zoom_Conversion_On_Both_Sides()
    {
        // cameraInto's zoom is the 256-px zoom: MapLibre's 512-px zoom is
        // one LOWER, so an adapter adds 1. Both descriptions of the
        // contract must say so, with the formula.
        string js = Regex.Replace(Read("wwwroot", "js", "mapTestHandle.js"), @"\s+", " ");
        string cs = Regex.Replace(Read("Services", "Js", "IMapTestApi.cs").Replace("///", ""), @"\s+", " ");
        foreach (var doc in new[] { js, cs })
        {
            await Assert.That(doc).Contains("log2(worldWidthCssPx / 256)");
            await Assert.That(doc).Contains("getZoom() + 1");
            await Assert.That(doc).Contains("reads one lower");
            await Assert.That(doc).Contains("log2(scale / 256)");
            await Assert.That(doc).DoesNotContain("reads one higher");
        }
    }
}
