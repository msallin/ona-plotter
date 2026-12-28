using System.Text.RegularExpressions;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests;

/// <summary>
/// The legend's symbol swatches stand on the deep water of the chart's look
/// (<c>--legend-ground</c> in <c>app.css</c>), a copy of the S-57 palettes'
/// colour that nothing else holds to them.
/// </summary>
public class ChartLegendGroundTests
{
    [Test]
    [Arguments(ChartThemeKind.Dark)]
    [Arguments(ChartThemeKind.Light)]
    [Arguments(ChartThemeKind.HighContrast)]
    public async Task The_Legend_Stands_On_The_Looks_Deep_Water(ChartThemeKind kind)
    {
        string css = RepoFiles.Read("OnaPlotter", "wwwroot", "css", "app.css");
        var m = Regex.Match(css,
            $@"\.legend-list\[data-chart-theme=""{kind.CssName()}""\]\s*\{{\s*--legend-ground:\s*(#[0-9a-fA-F]{{6}});");

        var deep = S57Style.Chart.PaletteOf(kind)[(int)S57Color.Deep];

        await Assert.That(m.Success).IsTrue();
        await Assert.That(m.Groups[1].Value.ToLowerInvariant()).IsEqualTo($"#{deep.R:x2}{deep.G:x2}{deep.B:x2}");
    }
}
