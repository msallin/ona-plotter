using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests;

/// <summary>
/// The legend's symbol swatches stand on the deep water of the chart's look
/// (<c>--map-legend-ground</c> in the chart's token blocks), a copy of the S-57 palettes'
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
        string ground = AppCss.Declarations($"[data-chart-theme=\"{kind.CssName()}\"]")["--map-legend-ground"];
        var deep = S57Style.Chart.PaletteOf(kind)[(int)S57Color.Deep];

        await Assert.That(ground.ToLowerInvariant()).IsEqualTo($"#{deep.R:x2}{deep.G:x2}{deep.B:x2}");
    }
}
