using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Settings;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The live figures beside the heading and COG settings.</summary>
public sealed class LiveDirectionsTests
{
    private static double Radians(double degrees) => degrees * GeoMath.DegToRad;

    [Test]
    public async Task FiguresFollowTheData_ASecondApart_AndNeverRead360()
    {
        await using var ctx = new BunitContext();
        var client = new FakeSignalkClient();
        var time = new FakeTimeProvider();
        ctx.Services.AddSingleton<ISignalkClient>(client);
        ctx.Services.AddSingleton<TimeProvider>(time);
        int reads = 0;
        var cut = ctx.Render<LiveDirections>(p => p
            .Add(x => x.TrueReading, d => { reads++; return d.HeadingTrue; })
            .Add(x => x.MagneticReading, d => d.HeadingMagnetic));
        await Assert.That(cut.Find("span").TextContent).IsEqualTo("Live: True = --\u00B0, Magnetic = --\u00B0");

        client.Data.Apply(SkPaths.Navigation.HeadingTrue, Radians(359.7));
        client.RaiseDataChanged();
        await Assert.That(cut.Find("span").TextContent).IsEqualTo("Live: True = 000\u00B0, Magnetic = --\u00B0");

        client.Data.Apply(SkPaths.Navigation.HeadingMagnetic, Radians(91));
        client.RaiseDataChanged();
        await Assert.That(cut.Find("span").TextContent).EndsWith("Magnetic = --\u00B0");

        await cut.InvokeAsync(() => time.Advance(TimeSpan.FromSeconds(1)));
        await Assert.That(cut.Find("span").TextContent).EndsWith("Magnetic = 091\u00B0");

        // Neither the refresh that waits nor new data reaches it once it is gone.
        client.RaiseDataChanged();
        await ctx.DisposeComponentsAsync();
        reads = 0;
        time.Advance(TimeSpan.FromSeconds(1));
        client.RaiseDataChanged();

        await Assert.That(reads).IsEqualTo(0);
    }
}
