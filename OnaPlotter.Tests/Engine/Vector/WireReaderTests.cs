using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary><see cref="WireReader"/> on bytes written by hand.</summary>
public class WireReaderTests
{
    private static WireReader Reader(params byte[] message) => new(message, new ByteRange(0, message.Length));

    private static (bool Read, DecodeFailure Failure) Skip(WireType wire, params byte[] message)
    {
        var reader = Reader(message);
        bool read = reader.Skip(wire) && reader.AtEnd;
        return (read, reader.Failure);
    }

    [Test]
    public async Task A_Field_Nothing_Knows_Is_Passed_Over_Whole()
    {
        var passed = (true, DecodeFailure.None);
        await Assert.That(Skip(WireType.Varint, 0x96, 0x01)).IsEqualTo(passed);
        await Assert.That(Skip(WireType.Fixed64, 1, 2, 3, 4, 5, 6, 7, 8)).IsEqualTo(passed);
        await Assert.That(Skip(WireType.Bytes, 2, 1, 2)).IsEqualTo(passed);
        await Assert.That(Skip(WireType.Fixed32, 1, 2, 3, 4)).IsEqualTo(passed);
        await Assert.That(Skip(WireType.StartGroup)).IsEqualTo((false, DecodeFailure.TooDeep));
        await Assert.That(Skip(WireType.EndGroup)).IsEqualTo((false, DecodeFailure.BadWireType));
    }

    [Test]
    public async Task A_Varint_That_Does_Not_End_Is_Refused()
    {
        var reader = Reader([.. Enumerable.Repeat((byte)0x80, DecodeLimits.MaxVarintBytes), 0x01]);
        bool read = reader.TryVarint(out _);
        var failure = reader.Failure;
        await Assert.That(read).IsFalse();
        await Assert.That(failure).IsEqualTo(DecodeFailure.Truncated);
    }

    [Test]
    public async Task A_Length_Beyond_The_Message_Is_Refused()
    {
        var reader = Reader(3, 1, 2);
        bool read = reader.TryBytes(WireType.Bytes, out _);
        var failure = reader.Failure;
        await Assert.That(read).IsFalse();
        await Assert.That(failure).IsEqualTo(DecodeFailure.Truncated);
    }

    [Test]
    public async Task A_Field_Of_Another_Encoding_Is_Not_Read()
    {
        var reader = Reader(1, 2, 3, 4, 5, 6, 7, 8);
        bool bytes = reader.TryBytes(WireType.Varint, out _);
        var reader2 = Reader(1, 2, 3, 4);
        bool single = reader2.TryFloat(WireType.Varint, out _);
        var reader3 = Reader(1, 2, 3, 4, 5, 6, 7, 8);
        bool wide = reader3.TryDouble(WireType.Varint, out _);
        await Assert.That(new[] { bytes, single, wide }).IsEquivalentTo([false, false, false]);
    }
}
