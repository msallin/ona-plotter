using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Map.Layers;
using OnaPlotter.Services;

namespace OnaPlotter.Tests.Components;

/// <summary>bUnit tests for MiscSection: what its rows say.</summary>
public class MiscSectionTests
{
    [Test]
    public async Task AisLabelsRow_SaysDistressBeaconsAlwaysShow()
    {
        // Labels off hides vessel names but never a SART, AIS-MOB or
        // EPIRB name; the row tells the helm so.
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton<IAppSettings>(new FakeSettings());
        var cut = ctx.Render<MiscSection>();
        cut.Find(".section-toggle").Click();
        var row = cut.FindAll(".chart-item").Single(r => r.TextContent.Contains("AIS labels"));
        await Assert.That(row.QuerySelector(".chart-desc")!.TextContent).Contains("Distress beacons always show");
    }
}
