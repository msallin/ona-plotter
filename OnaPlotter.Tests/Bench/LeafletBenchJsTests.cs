using OnaPlotter.Services.Bench;
using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Bench;

/// <summary>
/// Pins the Leaflet <see cref="IBenchApi"/> wire shape (export names and
/// arguments the two Leaflet modules' benchSet* functions take) and the
/// C# side of <c>bench.js</c> (<see cref="BenchJs"/>).
/// </summary>
public class LeafletBenchJsTests
{
    [Test]
    public async Task Each_Call_Passes_Its_Payload_As_One_Argument()
    {
        var fake = new RecordingJsRef();
        var sut = new LeafletBenchJs(new SafeJsModule(fake));
        string[] labels = ["NORTH STAR 001", "SEA WIND 002"];
        double[] icons = [43.2, -7.6, 90, 1];
        double[] lonLat = [-7.6, 43.2, -7.59, 43.21];
        byte[] bucket = [1, 2];

        await sut.SetLabelsAsync(labels);
        await sut.SetIconsAsync(icons);
        await sut.SetTrackAsync(lonLat, bucket);
        await sut.SetBearingAsync(270);

        var calls = fake.Calls;
        await Assert.That(calls.Select(c => c.id)).IsEquivalentTo(new[]
            { "benchSetLabels", "benchSetIcons", "benchSetTrack", "benchSetBearing" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // The label table must not be spread into one argument per label.
        await Assert.That(calls[0].args.Length).IsEqualTo(1);
        await Assert.That(calls[0].args[0]).IsSameReferenceAs(labels);
        await Assert.That(calls[1].args[0]).IsSameReferenceAs(icons);
        await Assert.That(calls[2].args.Length).IsEqualTo(3);
        await Assert.That(calls[2].args[0]).IsSameReferenceAs(lonLat);
        await Assert.That(calls[2].args[1]).IsSameReferenceAs(bucket);
        await Assert.That(calls[2].args[2]).IsSameReferenceAs(SpeedColor.PaletteFor(nightMode: false));
        await Assert.That(calls[3].args[0]).IsEqualTo(270.0);
    }

    [Test]
    public async Task Camera_Table_Crosses_As_The_Bytes_Of_Its_Doubles()
    {
        var fake = new RecordingJsRef();
        var sut = new BenchJs(fake);
        double[] table = [43.2, -7.6, 13, 0, 43.2, -7.59, 13.5, 90];

        await sut.StartCameraLoopAsync(table, 4);

        var (id, args) = fake.Calls.Single();
        await Assert.That(id).IsEqualTo("startCameraLoop");
        var bytes = (byte[])args[0]!;
        await Assert.That(BenchStats.AsDoubles(bytes).ToArray()).IsEquivalentTo(table);
        await Assert.That(args[1]).IsEqualTo(4.0);
    }

    [Test]
    public async Task Probes_Use_The_bench_js_Names_And_Disposal_Stops_Then_Gates_Them()
    {
        var fake = new RecordingJsRef();
        var sut = new BenchJs(fake);
        await sut.SetCameraAsync(new BenchCamera(43.2, -7.6, 13, 45));
        await sut.MeasureCameraJumpAsync(new BenchCamera(43.23, -7.6, 16, 0), 20_000);
        await sut.MeasureInputToPhotonAsync("mapDiv", "pinch");
        await sut.DisposeAsync();
        await sut.StartFrameSamplerAsync(60_000);
        var after = await sut.StopFrameSamplerAsync();

        await Assert.That(fake.Calls.Select(c => c.id)).IsEquivalentTo(new[]
            { "setBenchCamera", "measureCameraJump", "measureInputToPhoton", "stopAll" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(fake.Calls[0].args).IsEquivalentTo(new object?[] { 43.2, -7.6, 13.0, 45.0 });
        await Assert.That(fake.Calls[1].args).IsEquivalentTo(new object?[] { 43.23, -7.6, 16.0, 0.0, 20_000.0 });
        await Assert.That(fake.Calls[2].args).IsEquivalentTo(new object?[] { "mapDiv", "pinch" });
        await Assert.That(after.Samples).IsEmpty();
    }
}
