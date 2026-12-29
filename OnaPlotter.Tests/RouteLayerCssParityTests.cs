using System.Text.RegularExpressions;
using OnaPlotter.Engine.Layers.Routes;

namespace OnaPlotter.Tests;

/// <summary>The route layer's compact chart is the stylesheet's: the query of
/// app.css that sets <c>--map-tier: compact</c>.</summary>
public partial class RouteLayerCssParityTests
{
    [GeneratedRegex(@"@container map \(max-width: (\d+)px\) or \(max-height: (\d+)px\)\s*\{[^}]*--map-tier: compact;")]
    private static partial Regex CompactQuery();

    [Test]
    public async Task TheCompactLimits_AreThoseOfTheStylesheet()
    {
        var query = CompactQuery().Match(AppCss.Text);

        await Assert.That(query.Success).IsTrue();
        await Assert.That(query.Groups[1].Value).IsEqualTo($"{RouteLayer.CompactMaxWidthPx}");
        await Assert.That(query.Groups[2].Value).IsEqualTo($"{RouteLayer.CompactMaxHeightPx}");
    }
}
