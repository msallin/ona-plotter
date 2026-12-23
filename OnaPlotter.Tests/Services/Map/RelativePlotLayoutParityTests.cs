using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins that <c>relativePlot.js</c> reads the record
/// <see cref="RelativePlotModel"/> packs: every constant of
/// <see cref="RelativePlotLayout"/> has its twin in the JS
/// <c>LAYOUT</c> / <c>FLAG</c> / <c>CODE</c> tables with the same value,
/// and the JS tables hold nothing C# doesn't know. A layout change made on
/// one side only would draw the MOB where a target belongs. Also pins the
/// side legend's width, which the renderer lays out for and the CSS
/// applies.
/// </summary>
public class RelativePlotLayoutParityTests
{
    private static readonly string WebRoot = Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "OnaPlotter", "wwwroot");

    private static string Read(params string[] parts)
    {
        var path = Path.Combine([WebRoot, .. parts]);
        // A missing file is a broken checkout or a moved file, never a pass.
        if (!File.Exists(path)) throw new FileNotFoundException("The parity test needs the repo file", path);
        return File.ReadAllText(path);
    }

    // A frozen table: "export const LAYOUT = Object.freeze({ flags: 0, ... });"
    // -> name "LAYOUT", body "flags: 0, ...".
    private static readonly Regex Table = new(
        @"export const (?<name>[A-Z]+) = Object\.freeze\(\{(?<body>.*?)\}\);", RegexOptions.Singleline | RegexOptions.Compiled);

    // One integer entry of a table body: "    rangeM: 1," -> key "rangeM", value "1".
    private static readonly Regex Entry = new(@"(?<key>\w+):\s*(?<value>-?\d+)\s*,", RegexOptions.Compiled);

    /// <summary>The C# constant each JS entry mirrors: LAYOUT keys are the
    /// slot names in camel case, FLAG and CODE carry their C# prefix.</summary>
    private static string CSharpName(string table, string key)
    {
        string pascal = char.ToUpperInvariant(key[0]) + key[1..];
        return table switch
        {
            "LAYOUT" => pascal,
            "CODE" => "Code" + pascal,
            "FLAG" => key switch
            {
                "ownPosition" or "fixLost" or "ownRotation" => "Flag" + pascal,
                _ => pascal,
            },
            _ => throw new InvalidOperationException($"Unknown table {table}"),
        };
    }

    [Test]
    public async Task Every_Layout_Constant_Has_Its_Twin_In_The_Renderer()
    {
        string js = Read("js", "relativePlot.js");

        var fromJs = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Match table in Table.Matches(js))
        {
            string name = table.Groups["name"].Value;
            if (name is not ("LAYOUT" or "FLAG" or "CODE")) continue;
            foreach (Match e in Entry.Matches(table.Groups["body"].Value))
                fromJs.Add(CSharpName(name, e.Groups["key"].Value), int.Parse(e.Groups["value"].Value, CultureInfo.InvariantCulture));
        }
        var fromCs = typeof(RelativePlotLayout)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral)
            .ToDictionary(f => f.Name, f => (int)f.GetRawConstantValue()!, StringComparer.Ordinal);

        await Assert.That(fromJs.Count).IsGreaterThan(30);
        await Assert.That(fromJs.Keys.Order()).IsEquivalentTo(fromCs.Keys.Order(),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        foreach (var (name, value) in fromCs)
            await Assert.That(fromJs[name]).IsEqualTo(value).Because(name);
    }

    [Test]
    public async Task The_Side_Legend_Is_As_Wide_As_The_Renderer_Lays_Out_For()
    {
        // "export const SIDE_LEGEND_FRACTION = 0.28;" against
        // ".relative-plot-legend[data-layout="side"] { max-width: 28%; ... }".
        string js = Read("js", "relativePlot.js");
        string css = Read("css", "app.css");
        var fraction = Regex.Match(js, @"export const SIDE_LEGEND_FRACTION = (?<f>[\d.]+);");
        var maxWidth = Regex.Match(css, @"\.relative-plot-legend\[data-layout=""side""\]\s*\{[^}]*max-width:\s*(?<p>[\d.]+)%;");

        await Assert.That(fraction.Success).IsTrue();
        await Assert.That(maxWidth.Success).IsTrue();
        await Assert.That(double.Parse(fraction.Groups["f"].Value, CultureInfo.InvariantCulture) * 100)
            .IsEqualTo(double.Parse(maxWidth.Groups["p"].Value, CultureInfo.InvariantCulture)).Within(1e-9);
    }
}
