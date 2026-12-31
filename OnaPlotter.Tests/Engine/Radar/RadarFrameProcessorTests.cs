using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Radar;
using static OnaPlotter.Tests.Engine.Radar.RadarFrames;
using static OnaPlotter.Tests.Engine.Radar.RadarPaletteTests;

namespace OnaPlotter.Tests.Engine.Radar;

/// <summary>
/// <see cref="RadarFrameProcessor"/>: the frame rules (wire
/// range, control range, refusals, heading policy, outcomes).
/// 64 spokes, maxSpokeLength 16: 4 cells, row 16 east.
/// </summary>
public class RadarFrameProcessorTests
{
    private sealed class Rig
    {
        public readonly RecordingLogger<RadarFrameProcessor> Log = new();
        public readonly RadarPolarImage Image;
        public readonly RadarFrameProcessor Processor;
        public RadarSocketStats Stats = new();
        public int Resets;

        public Rig(int controlRange = 1000, double? heading = 0)
        {
            Image = new RadarPolarImage(64, 16, false, TestLegend(), false);
            Image.Observer = new ResetCounter(this);
            Processor = new RadarFrameProcessor("r1", Image, controlRange, Log) { HeadingRad = heading };
        }

        public RadarFrameOutcome Send(params TestSpoke[] spokes) => Processor.HandleFrame(Encode(spokes), ref Stats);

        public RadarFrameOutcome SendBytes(byte[] frame) => Processor.HandleFrame(frame, ref Stats);

        public int LitRows()
        {
            int n = 0;
            for (int r = 0; r < Image.Spokes; r++) if (Image.Row(r).ContainsAnyExcept((byte)0)) n++;
            return n;
        }

        private sealed class ResetCounter(Rig rig) : IRadarPaintObserver
        {
            public void Painted(int firstRow, int rowCount, uint sequence, ReadOnlySpan<byte> cells) { }

            public void Reset() => rig.Resets++;
        }
    }

    private static TestSpoke Echo(uint angle, uint range = 1000, uint? bearing = null)
        => new(angle, range, Cells(16, (15, 4)), bearing);

    [Test]
    public async Task AWireRangeChangeMidBatch_ClearsAndRescales()
    {
        var rig = new Rig();
        var outcome = rig.Send(Echo(16, 1000), Echo(48, 2000));
        await Assert.That(outcome).IsEqualTo(RadarFrameOutcome.Painted);
        await Assert.That(rig.Processor.Range).IsEqualTo(2000u);
        await Assert.That(rig.Processor.WireRange).IsEqualTo(2000u);
        await Assert.That(rig.Image.Row(16)[3]).IsEqualTo((byte)0);       // the old-scale echo is cleared
        await Assert.That(rig.Image.Row(48)[3]).IsEqualTo((byte)4);
    }

    [Test]
    public async Task TheFirstWireRange_ClearsEvenWhenItEqualsTheControlRange()
    {
        // The first wire range always resets.
        var rig = new Rig(controlRange: 1000);
        rig.Send(Echo(16, 1000));
        await Assert.That(rig.Resets).IsEqualTo(1);
        await Assert.That(rig.Processor.Range).IsEqualTo(1000u);
        rig.Send(Echo(17, 1000));
        await Assert.That(rig.Resets).IsEqualTo(1);
    }

    [Test]
    public async Task TheControlRange_SizesThePictureOnlyUntilAWireRangeIsKnown()
    {
        var rig = new Rig();
        rig.Processor.SetControlRange(1500);
        await Assert.That(rig.Processor.Range).IsEqualTo(1500u);
        await Assert.That(rig.Resets).IsEqualTo(1);
        rig.Processor.SetControlRange(1500);
        rig.Processor.SetControlRange(0);
        rig.Processor.SetControlRange(-5);
        await Assert.That(rig.Processor.Range).IsEqualTo(1500u);
        await Assert.That(rig.Resets).IsEqualTo(1);

        rig.Send(Echo(16, 2000));
        rig.Processor.SetControlRange(3000);
        await Assert.That(rig.Processor.Range).IsEqualTo(2000u);
        await Assert.That(rig.Image.Row(16)[3]).IsEqualTo((byte)4);       // picture kept
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task ANonPositiveControlRange_ReadsAs1000Metres(int range)
    {
        await Assert.That(new Rig(controlRange: range).Processor.Range).IsEqualTo(1000u);
    }

    [Test]
    public async Task ARangeChangeMidFrame_DiscardsWhatTheFramePaintedBeforeIt()
    {
        // No own heading: a bearing spoke at 1000 m paints, then a 2000 m
        // spoke without a bearing clears the picture and can't be placed.
        var rig = new Rig(heading: null);
        var outcome = rig.Send(Echo(0, 1000, bearing: 16), Echo(20, 2000));
        await Assert.That(rig.LitRows()).IsEqualTo(0);
        await Assert.That(outcome).IsEqualTo(RadarFrameOutcome.Unplaced);
    }

    [Test]
    public async Task ASpokeWithoutData_IsRefused_AndChangesNothing()
    {
        var rig = new Rig();
        var outcome = rig.Send(new TestSpoke(16, 2000, []));
        await Assert.That(outcome).IsEqualTo(RadarFrameOutcome.Refused);
        await Assert.That(rig.Processor.WireRange).IsEqualTo(0u);
        await Assert.That(rig.Stats.SpokesRejected).IsEqualTo(1);
        await Assert.That(rig.Stats.LastReject).IsEqualTo(RadarRejectReason.EmptyData);
    }

    [Test]
    public async Task ASpokeWithoutARange_PaintsAtTheCurrentGeometry()
    {
        var rig = new Rig();
        await Assert.That(rig.Send(Echo(16, range: 0))).IsEqualTo(RadarFrameOutcome.Painted);
        await Assert.That(rig.Image.Row(16)[3]).IsEqualTo((byte)4);
        await Assert.That(rig.Processor.WireRange).IsEqualTo(0u);
    }

    [Test]
    public async Task SpokesOutsideTheRevolution_AreDroppedCountedAndWarnedOnce()
    {
        var rig = new Rig();
        var outcome = rig.Send(Echo(64), Echo(100));
        await Assert.That(outcome).IsEqualTo(RadarFrameOutcome.Refused);
        await Assert.That(rig.LitRows()).IsEqualTo(0);
        await Assert.That(rig.Stats.SpokesRejected).IsEqualTo(2);
        await Assert.That(rig.Stats.LastRejectAngle).IsEqualTo(100L);
        await Assert.That(rig.Stats.MaxAngleSeen).IsEqualTo(100L);
        await Assert.That(rig.Processor.WireRange).IsEqualTo(0u);         // a dropped spoke never moves the geometry
        await Assert.That(rig.Log.Entries.Count).IsEqualTo(1);
        // The warning names the count the overlay expects and the largest
        // angle seen so far, to tell a wrong spokesPerRevolution.
        await Assert.That(rig.Log.Entries[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(rig.Log.Entries[0].Message)
            .IsEqualTo("Radar r1: dropping spokes outside 0..63: 64 (spokesPerRevolution 64, max angle seen 64)");
        await Assert.That(rig.Stats.DescribeLastReject(64))
            .IsEqualTo("angle out of range (100, spokesPerRevolution 64, max angle seen 100)");
    }

    [Test]
    public async Task WithTheWireBearingInUse_AnOutOfRangeBearingIsDropped()
    {
        var rig = new Rig();
        rig.Processor.UseWireBearing = true;
        await Assert.That(rig.Send(Echo(16, bearing: 64))).IsEqualTo(RadarFrameOutcome.Refused);
        await Assert.That(rig.Stats.SpokesRejected).IsEqualTo(1);
        // The bearing is what was out of range, and what is named.
        await Assert.That(rig.Stats.LastRejectAngle).IsEqualTo(64);
    }

    [Test]
    public async Task WithoutOwnHeading_AnOutOfRangeWireBearingIsDropped_NotUnplaced()
    {
        // A refused spoke says nothing about heading.
        var rig = new Rig(heading: null);
        await Assert.That(rig.Send(Echo(16, bearing: 64))).IsEqualTo(RadarFrameOutcome.Refused);
    }

    [Test]
    public async Task AnUnpaintedBearing_IsNotChecked()
    {
        // Own heading places the spoke; its bad bearing is irrelevant.
        var rig = new Rig();
        await Assert.That(rig.Send(Echo(16, bearing: 999))).IsEqualTo(RadarFrameOutcome.Painted);
    }

    [Test]
    public async Task WithoutATrueHeadingOrAWireBearing_NothingIsPainted()
    {
        // A boat publishing only magnetic heading without variation.
        var rig = new Rig(heading: null);
        await Assert.That(rig.Send(Echo(16))).IsEqualTo(RadarFrameOutcome.Unplaced);
        await Assert.That(rig.LitRows()).IsEqualTo(0);
        await Assert.That(rig.Processor.WireRange).IsEqualTo(1000u);      // the geometry still follows the wire
        await Assert.That(rig.Stats.LastReject).IsEqualTo(RadarRejectReason.NoHeading);
        await Assert.That(rig.Stats.SpokesAccepted).IsEqualTo(1);
    }

    [Test]
    public async Task ANaNHeading_CountsAsNoHeading()
    {
        var rig = new Rig(heading: double.NaN);
        await Assert.That(rig.Send(Echo(16))).IsEqualTo(RadarFrameOutcome.Unplaced);
    }

    [Test]
    public async Task WithoutOwnHeading_TheWireBearingPlacesTheSpoke()
    {
        var rig = new Rig(heading: null);
        await Assert.That(rig.Send(Echo(0, bearing: 16))).IsEqualTo(RadarFrameOutcome.Painted);
        await Assert.That(rig.Image.Row(16)[3]).IsEqualTo((byte)4);
    }

    [Test]
    public async Task WithoutOwnHeading_TheBearingsTellTheHeading_OnceAFrame()
    {
        var rig = new Rig(heading: null);
        var told = new List<double>();
        rig.Processor.WireHeadingRead = told.Add;

        // 16 spokes of 64 are a quarter turn.
        rig.Send(Echo(10, bearing: 26), Echo(11, bearing: 27));

        await Assert.That(told.Count).IsEqualTo(1);
        await Assert.That(told[0]).IsEqualTo(Math.PI / 2).Within(1e-12);
    }

    [Test]
    public async Task OwnTrueHeading_WinsOverTheWireBearingByDefault()
    {
        var rig = new Rig(heading: Math.PI / 2);
        rig.Send(Echo(0, bearing: 0));
        await Assert.That(rig.Image.Row(16)[3]).IsEqualTo((byte)4);
        await Assert.That(rig.Image.Row(0)[3]).IsEqualTo((byte)0);
    }

    [Test]
    public async Task TheWireBearing_WinsWhenTheHelmOptsIn()
    {
        var rig = new Rig(heading: Math.PI / 2);
        rig.Processor.UseWireBearing = true;
        rig.Send(Echo(0, bearing: 32));
        await Assert.That(rig.Image.Row(32)[3]).IsEqualTo((byte)4);
        await Assert.That(rig.Image.Row(16)[3]).IsEqualTo((byte)0);
    }

    [Test]
    public async Task AFrameWithOnlyRefusedSpokes_IsRefused()
    {
        var rig = new Rig();
        await Assert.That(rig.Send(Echo(99))).IsEqualTo(RadarFrameOutcome.Refused);
    }

    [Test]
    public async Task AFrameWithoutSpokes_IsRefusedAsEmpty()
    {
        var rig = new Rig();
        await Assert.That(rig.SendBytes([])).IsEqualTo(RadarFrameOutcome.Refused);
        await Assert.That(rig.Stats.LastReject).IsEqualTo(RadarRejectReason.EmptyFrame);
        await Assert.That(rig.Stats.SpokesRejected).IsEqualTo(0);
    }

    [Test]
    public async Task ABadFrame_PaintsNothing_AndNamesTheError()
    {
        var rig = new Rig();
        byte[] frame = [.. Encode(Echo(16)), .. WrapSpokeBody([(6 << 3) | 1, 1, 2])];
        await Assert.That(rig.SendBytes(frame)).IsEqualTo(RadarFrameOutcome.BadFrame);
        await Assert.That(rig.LitRows()).IsEqualTo(0);
        await Assert.That(rig.Stats.LastReject).IsEqualTo(RadarRejectReason.Decode);
        await Assert.That(rig.Stats.LastDecodeError).IsEqualTo(RadarDecodeError.Fixed64RanOffEnd);
        await Assert.That(rig.Stats.DescribeLastReject(64)).IsEqualTo("decode error (Fixed64RanOffEnd)");
    }

    [Test]
    public async Task Stats_CountAcceptedSpokesAndTheLargestAngle()
    {
        var rig = new Rig();
        rig.Send(Echo(10), Echo(63), Echo(7));
        await Assert.That(rig.Stats.SpokesAccepted).IsEqualTo(3);
        await Assert.That(rig.Stats.MaxAngleSeen).IsEqualTo(63L);
        await Assert.That(rig.Stats.LastReject).IsEqualTo(RadarRejectReason.None);
        await Assert.That(rig.Stats.DescribeLastReject(64)).IsEqualTo("none");
    }

    [Test]
    public async Task ASpokeWithAFieldPast32Bits_IsRefused_TheRestOfTheFramePaints()
    {
        var rig = new Rig();
        byte[] bad = WrapSpokeBody([(1 << 3) | 0, .. VarintBytes((1UL << 32) + 16), (3 << 3) | 0, 0xe8, 0x07, (5 << 3) | 2, 4, 0, 0, 0, 4]);
        var outcome = rig.SendBytes([.. bad, .. Encode(Echo(20))]);
        await Assert.That(outcome).IsEqualTo(RadarFrameOutcome.Painted);
        await Assert.That(rig.Stats.SpokesRejected).IsEqualTo(1);
        await Assert.That(rig.Stats.SpokesAccepted).IsEqualTo(1);
        await Assert.That(rig.Image.Row(20)[3]).IsEqualTo((byte)4);
        await Assert.That(rig.Image.Row(16)[3]).IsEqualTo((byte)0);       // not painted as angle 16 (2^32 + 16 truncated)
        await Assert.That(rig.Stats.DescribeLastReject(64)).IsEqualTo("value past 32 bits");
        // A frame of only such a spoke is no evidence of a stream.
        await Assert.That(rig.SendBytes(bad)).IsEqualTo(RadarFrameOutcome.Refused);
    }

    [Test]
    public async Task ALegendOver256Entries_IsWarnedOnce()
    {
        var pixels = Enumerable.Range(0, 300).Select(_ => Px("normal", 1, 2, 3, 255)).ToArray();
        var image = new RadarPolarImage(64, 16, false, new RadarLegend { Pixels = pixels }, false);
        var log = new RecordingLogger<RadarFrameProcessor>();
        _ = new RadarFrameProcessor("r1", image, 1000, log);
        await Assert.That(log.Entries.Single().Message).IsEqualTo("Radar r1: legend has 300 entries; the 44 past 256 are ignored");
        var quiet = new RecordingLogger<RadarFrameProcessor>();
        _ = new RadarFrameProcessor("r1", new RadarPolarImage(64, 16, false, TestLegend(), false), 1000, quiet);
        await Assert.That(quiet.Entries.Count).IsEqualTo(0);
    }

    [Test]
    public async Task TheLastRefusal_IsNamedForTheLog()
    {
        var rig = new Rig(heading: null);
        rig.SendBytes([]);
        await Assert.That(rig.Stats.DescribeLastReject(64)).IsEqualTo("frame without spokes");
        rig.Send(new TestSpoke(16, 1000, []));
        await Assert.That(rig.Stats.DescribeLastReject(64)).IsEqualTo("empty data");
        rig.Send(Echo(16));
        await Assert.That(rig.Stats.DescribeLastReject(64)).IsEqualTo("no heading");
    }
}
