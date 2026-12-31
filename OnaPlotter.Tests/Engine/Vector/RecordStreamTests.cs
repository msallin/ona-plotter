using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary><see cref="RecordStream{T}"/>: what the room it holds is told to
/// be.</summary>
public class RecordStreamTests
{
    [Test]
    public async Task Its_Capacity_Is_The_Bytes_It_Has_Room_For()
    {
        var stream = new RecordStream<double>();
        stream.Append(100);

        await Assert.That(stream.Capacity).IsGreaterThanOrEqualTo(100 * sizeof(double));
        await Assert.That(stream.Capacity % sizeof(double)).IsEqualTo(0);

        stream.Release();
        await Assert.That((stream.Count, stream.Capacity)).IsEqualTo((0, 0L));
    }
}
