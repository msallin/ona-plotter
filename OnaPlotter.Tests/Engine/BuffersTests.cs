using OnaPlotter.Engine;

namespace OnaPlotter.Tests.Engine;

/// <summary><see cref="Buffers"/>: an array long enough stays, one too short is
/// replaced by one of at least double its length.</summary>
public class BuffersTests
{
    [Test]
    public async Task An_Array_Long_Enough_Is_Kept_And_One_Too_Short_Grows_To_At_Least_Double()
    {
        var buffer = new int[20];
        var first = buffer;
        Buffers.EnsureCapacityDiscarding(ref buffer, 20);
        Buffers.EnsureCapacityKeeping(ref buffer, 20);
        await Assert.That(buffer).IsSameReferenceAs(first);

        buffer[3] = 7;
        Buffers.EnsureCapacityKeeping(ref buffer, 21);
        await Assert.That((buffer.Length, buffer[3])).IsEqualTo((40, 7));
        Buffers.EnsureCapacityDiscarding(ref buffer, 100);
        await Assert.That(buffer.Length).IsEqualTo(100);

        int[] none = [];
        Buffers.EnsureCapacityDiscarding(ref none, 1);
        await Assert.That(none.Length).IsEqualTo(16);
    }
}
