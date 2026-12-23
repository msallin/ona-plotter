using OnaPlotter.Engine.Radar;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.Radar.RadarFrames;

namespace OnaPlotter.Tests.Engine.Radar;

/// <summary>
/// <see cref="RadarSpokeDecoder"/>: the cases of
/// <c>__tests__/radarProtobuf.test.mjs</c> (its oracle), then what the port
/// does stricter than the JS, the varint edges, and the allocation pin.
/// </summary>
public class RadarSpokeDecoderTests
{
    private static RadarSpoke Single(byte[] frame)
    {
        var d = new RadarSpokeDecoder();
        var error = d.Decode(frame);
        if (error != RadarDecodeError.None) throw new InvalidOperationException($"decode failed: {error}");
        if (d.Spokes.Length != 1) throw new InvalidOperationException($"{d.Spokes.Length} spokes");
        return d.Spokes[0];
    }

    // --- The JS oracle ------------------------------------------------

    [Test]
    public async Task EmptyMessage_YieldsNoSpokes()
    {
        var d = new RadarSpokeDecoder();
        await Assert.That(d.Decode([])).IsEqualTo(RadarDecodeError.None);
        await Assert.That(d.Spokes.Length).IsEqualTo(0);
    }

    [Test]
    public async Task SingleSpoke_RequiredFieldsOnly_OptionalsReadAsNull()
    {
        byte[] frame = Encode(new TestSpoke(42, 2000, [1, 2, 3]));
        var s = Single(frame);
        await Assert.That(s.Angle).IsEqualTo(42u);
        await Assert.That(s.Range).IsEqualTo(2000u);
        await Assert.That(s.Bearing).IsNull();
        await Assert.That(s.Latitude).IsNull();
        await Assert.That(s.Longitude).IsNull();
        await Assert.That(s.Data(frame).ToArray()).IsEquivalentTo(new byte[] { 1, 2, 3 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task SpokeWithBearingAndPosition()
    {
        byte[] frame = Encode(new TestSpoke(500, 3000, [0, 0, 5, 15], Bearing: 1024, Latitude: 47.4, Longitude: -122.5));
        var s = Single(frame);
        await Assert.That(s.Angle).IsEqualTo(500u);
        await Assert.That(s.Bearing).IsEqualTo(1024u);
        await Assert.That(s.Range).IsEqualTo(3000u);
        await Assert.That(s.Latitude).IsEqualTo(47.4);
        await Assert.That(s.Longitude).IsEqualTo(-122.5);
        await Assert.That(s.Data(frame).ToArray()).IsEquivalentTo(new byte[] { 0, 0, 5, 15 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task TimeField_IsSkipped_FieldsAfterItIntact()
    {
        // 2025-01-01 in ms: a uint64 varint the decoder skips.
        byte[] frame = Encode(new TestSpoke(1, 100, [7, 8, 9], Time: 1_735_689_600_000));
        var s = Single(frame);
        await Assert.That(s.Angle).IsEqualTo(1u);
        await Assert.That(s.Range).IsEqualTo(100u);
        await Assert.That(s.Data(frame).ToArray()).IsEquivalentTo(new byte[] { 7, 8, 9 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task MultiSpokeMessage_DecodedInOrder()
    {
        byte[] frame = Encode(new TestSpoke(0, 1000, [1]), new TestSpoke(1, 1000, [2]), new TestSpoke(2, 1000, [3]));
        var d = new RadarSpokeDecoder();
        await Assert.That(d.Decode(frame)).IsEqualTo(RadarDecodeError.None);
        var angles = d.Spokes.ToArray().Select(s => s.Angle).ToArray();
        var first = d.Spokes.ToArray().Select(s => frame[s.DataOffset]).ToArray();
        await Assert.That(angles).IsEquivalentTo(new uint[] { 0, 1, 2 }, CollectionOrdering.Matching);
        await Assert.That(first).IsEquivalentTo(new byte[] { 1, 2, 3 }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(0xF0000000u)]
    [Arguments(uint.MaxValue)]
    public async Task RangePast28Bits_DecodesWithoutSignFlip(uint range)
    {
        await Assert.That(Single(Encode(new TestSpoke(0, range, [0]))).Range).IsEqualTo(range);
    }

    [Test]
    public async Task Doubles_AreLittleEndian()
    {
        await Assert.That(Single(Encode(new TestSpoke(0, 100, [0], Latitude: 52.37019512))).Latitude)
            .IsEqualTo(52.37019512);
    }

    [Test]
    public async Task EmptyData_IsAllowed()
    {
        // Zero-range spoke, as at startup or a range change.
        await Assert.That(Single(Encode(new TestSpoke(0, 0, []))).DataLength).IsEqualTo(0);
    }

    [Test]
    public async Task Data_IsAViewIntoTheFrame()
    {
        // The paint path reads thousands of bytes per frame: no copy.
        byte[] frame = Encode(new TestSpoke(0, 10, [1, 2, 3, 4]));
        var s = Single(frame);
        await Assert.That(frame.AsSpan(s.DataOffset, s.DataLength).ToArray()).IsEquivalentTo(new byte[] { 1, 2, 3, 4 }, CollectionOrdering.Matching);
        await Assert.That(s.DataOffset + s.DataLength).IsEqualTo(frame.Length);
    }

    [Test]
    public async Task UnknownTopLevelField_IsSkipped()
    {
        // Forward compatibility: a server adds top-level field 7 (varint).
        byte[] frame = [(7 << 3) | 0, .. VarintBytes(999), .. Encode(new TestSpoke(5, 500, [9]))];
        await Assert.That(Single(frame).Angle).IsEqualTo(5u);
    }

    [Test]
    public async Task UnknownSpokeField_IsSkipped()
    {
        // Field 9 as a fixed64 between angle and range.
        byte[] frame = WrapSpokeBody([(1 << 3) | 0, 5, (9 << 3) | 1, 1, 2, 3, 4, 5, 6, 7, 8, (3 << 3) | 0, .. VarintBytes(1000)]);
        var s = Single(frame);
        await Assert.That(s.Angle).IsEqualTo(5u);
        await Assert.That(s.Range).IsEqualTo(1000u);
    }

    [Test]
    public async Task UnknownFixed32AndLengthDelimitedFields_AreSkipped()
    {
        byte[] frame = WrapSpokeBody([(10 << 3) | 5, 1, 2, 3, 4, (11 << 3) | 2, 2, 9, 9, (1 << 3) | 0, 7]);
        await Assert.That(Single(frame).Angle).IsEqualTo(7u);
    }

    [Test]
    public async Task VarintOver10Bytes_Fails_RatherThanSpinning()
    {
        byte[] frame = WrapSpokeBody([(1 << 3) | 0, .. Enumerable.Repeat((byte)0xFF, 11)]);
        var d = new RadarSpokeDecoder();
        await Assert.That(d.Decode(frame)).IsEqualTo(RadarDecodeError.VarintTooLong);
    }

    [Test]
    public async Task TruncatedBytesField_Fails()
    {
        // data declares 100 bytes, 5 follow.
        byte[] frame = WrapSpokeBody([(5 << 3) | 2, .. VarintBytes(100), 1, 2, 3, 4, 5]);
        await Assert.That(new RadarSpokeDecoder().Decode(frame)).IsEqualTo(RadarDecodeError.BytesRanOffEnd);
    }

    [Test]
    public async Task TruncatedDouble_Fails()
    {
        byte[] frame = WrapSpokeBody([(1 << 3) | 0, 5, (6 << 3) | 1, 1, 2, 3]);
        await Assert.That(new RadarSpokeDecoder().Decode(frame)).IsEqualTo(RadarDecodeError.DoubleRanOffEnd);
    }

    [Test]
    public async Task RepeatDecodes_DoNotLeakState()
    {
        var d = new RadarSpokeDecoder();
        byte[] a = Encode(new TestSpoke(1, 10, [1]));
        await Assert.That(d.Decode(a)).IsEqualTo(RadarDecodeError.None);
        await Assert.That(d.Spokes[0].Angle).IsEqualTo(1u);
        byte[] b = Encode(new TestSpoke(99, 1000, [9]));
        await Assert.That(d.Decode(b)).IsEqualTo(RadarDecodeError.None);
        await Assert.That(d.Spokes.Length).IsEqualTo(1);
        await Assert.That(d.Spokes[0].Angle).IsEqualTo(99u);
        await Assert.That(d.Spokes[0].Data(b)[0]).IsEqualTo((byte)9);
    }

    [Test]
    public async Task ALowerCountFrame_ShowsOnlyItsOwnSpokes()
    {
        // The JS pool must release slots above the count; here the span
        // simply ends at the count.
        var d = new RadarSpokeDecoder();
        d.Decode(Encode(new TestSpoke(0, 100, [10]), new TestSpoke(1, 100, [20]), new TestSpoke(2, 100, [30])));
        d.Decode(Encode(new TestSpoke(99, 100, [99])));
        await Assert.That(d.Spokes.Length).IsEqualTo(1);
    }

    // --- Stricter than the JS -----------------------------------------

    [Test]
    public async Task AFailedFrame_LeavesNoSpokes()
    {
        // A frame decodes whole or not at all: the good first spoke of a
        // frame whose second is truncated is not painted.
        byte[] good = Encode(new TestSpoke(1, 10, [1]));
        byte[] frame = [.. good, .. WrapSpokeBody([(6 << 3) | 1, 1, 2])];
        var d = new RadarSpokeDecoder();
        await Assert.That(d.Decode(frame)).IsEqualTo(RadarDecodeError.DoubleRanOffEnd);
        await Assert.That(d.Spokes.Length).IsEqualTo(0);
    }

    [Test]
    public async Task ASpokeLongerThanTheFrame_Fails()
    {
        byte[] frame = [(2 << 3) | 2, 50, (1 << 3) | 0, 5];
        await Assert.That(new RadarSpokeDecoder().Decode(frame)).IsEqualTo(RadarDecodeError.BytesRanOffEnd);
    }

    [Test]
    public async Task AFieldRunningPastItsSpoke_Fails()
    {
        // The spoke claims 3 bytes, but its data field runs into the bytes
        // after it; the JS would read them as this spoke's data.
        byte[] frame = [(2 << 3) | 2, 3, (5 << 3) | 2, 4, 1, 2, 3, 4];
        await Assert.That(new RadarSpokeDecoder().Decode(frame)).IsEqualTo(RadarDecodeError.BytesRanOffEnd);
    }

    [Test]
    public async Task ADataLengthPastItsSpoke_ButInsideTheFrame_Fails()
    {
        // The realistic shape: a spoke whose data length claims the next
        // spoke's bytes, all of which lie inside the frame. Bounded by the
        // frame alone the field would read; bounded by its spoke it is
        // malformed, and nothing of the frame paints.
        byte[] next = Encode(new TestSpoke(2, 100, [5, 5, 5]));
        byte[] first = [(1 << 3) | 0, 1, (3 << 3) | 0, 100, (5 << 3) | 2, (byte)(2 + next.Length)];
        byte[] frame = [(2 << 3) | 2, (byte)(first.Length + 2), .. first, 7, 7, .. next];
        var d = new RadarSpokeDecoder();
        await Assert.That(d.Decode(frame)).IsEqualTo(RadarDecodeError.BytesRanOffEnd);
        await Assert.That(d.Spokes.Length).IsEqualTo(0);
    }

    [Test]
    public async Task AVarintRunningPastItsSpoke_Fails()
    {
        // A two-byte spoke whose angle varint continues into the byte
        // after it.
        byte[] frame = [(2 << 3) | 2, 2, (1 << 3) | 0, 0x80, 0x01];
        await Assert.That(new RadarSpokeDecoder().Decode(frame)).IsEqualTo(RadarDecodeError.VarintRanOffEnd);
    }

    [Test]
    [Arguments(AngleTag)]
    [Arguments(BearingTag)]
    [Arguments(RangeTag)]
    public async Task AUint32FieldPast32Bits_MarksOnlyItsSpoke(byte tag)
    {
        // The JS keeps 2^32 + 5 as a Number (an out-of-range angle); a
        // protobuf truncation would make it 5. Here the spoke is marked for
        // refusal, its field reads 0, and the spoke after it is untouched.
        byte[] frame = [.. WrapSpokeBody([tag, .. VarintBytes((1UL << 32) + 5), (5 << 3) | 2, 1, 9]),
            .. Encode(new TestSpoke(7, 100, [3]))];
        var d = new RadarSpokeDecoder();
        await Assert.That(d.Decode(frame)).IsEqualTo(RadarDecodeError.None);
        await Assert.That(d.Spokes.Length).IsEqualTo(2);
        await Assert.That(d.Spokes[0].ValueOutOfRange).IsTrue();
        await Assert.That(d.Spokes[0].DataLength).IsEqualTo(1);
        await Assert.That(d.Spokes[1].ValueOutOfRange).IsFalse();
        await Assert.That(d.Spokes[1].Angle).IsEqualTo(7u);
    }

    [Test]
    public async Task AUint32AtItsLimit_IsInRange()
    {
        var s = Single(Encode(new TestSpoke(uint.MaxValue, uint.MaxValue, [1], Bearing: uint.MaxValue)));
        await Assert.That(s.ValueOutOfRange).IsFalse();
        await Assert.That(s.Angle).IsEqualTo(uint.MaxValue);
    }

    private const byte AngleTag = (1 << 3) | 0;
    private const byte BearingTag = (2 << 3) | 0;
    private const byte RangeTag = (3 << 3) | 0;

    [Test]
    public async Task AKnownFieldWithTheWrongWireType_IsSkippedAsUnknown()
    {
        // data (field 5) sent as a varint: skipped, so the spoke has no
        // data (refused later as "empty data") instead of a varint read
        // as a length.
        byte[] frame = WrapSpokeBody([(1 << 3) | 0, 3, (5 << 3) | 0, 0x7f, (3 << 3) | 0, 9]);
        var s = Single(frame);
        await Assert.That(s.Angle).IsEqualTo(3u);
        await Assert.That(s.Range).IsEqualTo(9u);
        await Assert.That(s.DataLength).IsEqualTo(0);
    }

    [Test]
    [Arguments((byte)3)]
    [Arguments((byte)4)]
    [Arguments((byte)6)]
    [Arguments((byte)7)]
    public async Task GroupAndReservedWireTypes_Fail(byte wire)
    {
        await Assert.That(new RadarSpokeDecoder().Decode([(byte)((9 << 3) | wire), 0]))
            .IsEqualTo(RadarDecodeError.UnknownWireType);
    }

    [Test]
    public async Task TruncatedSkippedFixedFields_Fail()
    {
        await Assert.That(new RadarSpokeDecoder().Decode([(9 << 3) | 1, 1, 2, 3])).IsEqualTo(RadarDecodeError.Fixed64RanOffEnd);
        await Assert.That(new RadarSpokeDecoder().Decode([(9 << 3) | 5, 1, 2, 3])).IsEqualTo(RadarDecodeError.Fixed32RanOffEnd);
        await Assert.That(new RadarSpokeDecoder().Decode([(9 << 3) | 2, 5, 1])).IsEqualTo(RadarDecodeError.BytesRanOffEnd);
    }

    [Test]
    public async Task ATagCutShort_Fails()
    {
        await Assert.That(new RadarSpokeDecoder().Decode([0x80])).IsEqualTo(RadarDecodeError.VarintRanOffEnd);
    }

    // --- Varint edges ---------------------------------------------------

    [Test]
    [Arguments(0UL)]
    [Arguments(1UL)]
    [Arguments(127UL)]
    [Arguments(128UL)]
    [Arguments(1UL << 63)]
    [Arguments(ulong.MaxValue)]
    public async Task SkippedTime_AcceptsEveryUint64(ulong time)
    {
        var s = Single(Encode(new TestSpoke(3, 10, [1], Time: time)));
        await Assert.That(s.Angle).IsEqualTo(3u);
    }

    [Test]
    public async Task ATenthVarintByteOver1_IsPast64Bits()
    {
        byte[] frame = WrapSpokeBody([(4 << 3) | 0, .. Enumerable.Repeat((byte)0xFF, 9), 0x02]);
        await Assert.That(new RadarSpokeDecoder().Decode(frame)).IsEqualTo(RadarDecodeError.VarintTooLong);
    }

    [Test]
    public async Task RepeatedScalars_KeepTheLastValue()
    {
        byte[] frame = WrapSpokeBody([(1 << 3) | 0, 5, (1 << 3) | 0, 6]);
        await Assert.That(Single(frame).Angle).IsEqualTo(6u);
    }

    // --- Allocation ---------------------------------------------------------

    [Test]
    public async Task Decode_AllocatesNothingOnceGrown()
    {
        // A recreational radar frame: 32 spokes of 512 cells with every field.
        var spokes = Enumerable.Range(0, 32)
            .Select(i => new TestSpoke((uint)i, 1852, Full(512, 4), Bearing: (uint)i, Latitude: 43.2, Longitude: -7.6, Time: 1_735_689_600_000))
            .ToArray();
        byte[] frame = Encode(spokes);
        byte[] big = Encode([.. spokes, .. spokes, .. spokes]);
        var d = new RadarSpokeDecoder();
        long allocated = Allocations.MinOf(() =>
        {
            d.Decode(frame);
            d.Decode(big);
        }, iterations: 100);
        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(d.Spokes.Length).IsEqualTo(96);
    }
}
