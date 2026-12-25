using System.Text.RegularExpressions;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Guards against drift between <see cref="AisPalette"/> (C# source of
/// truth for on-chart glyph colour) and the <c>--map-ais-*</c> tokens
/// in <c>wwwroot/css/app.css</c>, which the Layers-panel legend swatches
/// read via <c>var()</c>.
/// <para>
/// Hardcoded hex values in the legend swatches would silently drift
/// whenever someone tuned a palette entry on the C# side. The tokens
/// live in one place; this test makes the
/// parity explicit so a tuning change that forgets to update the CSS
/// (or vice versa) fails in CI instead of landing with a subtly-wrong
/// legend.
/// </para>
/// </summary>
public class AisPaletteCssParityTests
{
    [Test]
    public async Task LegendAisTokens_MatchAisPaletteConstants()
    {
        string css = RepoFiles.Read("OnaPlotter", "wwwroot", "css", "app.css");

        // Expected: C# constant -> CSS token name. Add to this dict
        // when a new AisPalette entry earns a legend swatch.
        var expected = new Dictionary<Rgba, string>
        {
            { AisPalette.Sailing,    "--map-ais-sail" },
            { AisPalette.Fishing,    "--map-ais-fish" },
            { AisPalette.Cargo,      "--map-ais-commercial" },
        };

        foreach (var (palette, token) in expected)
        {
            // Match "--map-ais-sail: #e28862;" tolerating whitespace.
            var m = Regex.Match(css,
                $@"{Regex.Escape(token)}\s*:\s*(#[0-9a-fA-F]{{6}})\s*;",
                RegexOptions.IgnoreCase);
            await Assert.That(m.Success)
                .IsTrue()
                .Because($"CSS token {token} not found in app.css");
            string cssHex = m.Groups[1].Value.ToLowerInvariant();
            string paletteHex = $"#{palette.R:x2}{palette.G:x2}{palette.B:x2}";
            await Assert.That(cssHex)
                .IsEqualTo(paletteHex)
                .Because($"{token} in app.css ({cssHex}) drifted from " +
                         $"AisPalette ({paletteHex}); update one to match the other");
        }
    }
}
