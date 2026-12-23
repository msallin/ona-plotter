using OnaPlotter.Engine.Map.Labels;

namespace OnaPlotter.Tests.Engine.Map;

/// <summary><see cref="RecentTexts"/>: a text seen among the last few is
/// the same string, for no allocation; a new one is made and the oldest
/// goes.</summary>
public class RecentTextsTests
{
    [Test]
    public async Task A_Text_That_Comes_Back_Is_The_Same_String_And_Allocates_Nothing()
    {
        var texts = new RecentTexts();
        char[] a = "10min / 1.0nm".ToCharArray(), b = "10min / 1.1nm".ToCharArray();
        string first = texts.Get(a), second = texts.Get(b);
        bool flip = false;

        long allocated = Allocations.MinOf(() => texts.Get((flip = !flip) ? a : b), iterations: 100);

        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(texts.Get(a)).IsSameReferenceAs(first);
        await Assert.That(texts.Get(b)).IsSameReferenceAs(second);
        await Assert.That(second).IsEqualTo("10min / 1.1nm");
        await Assert.That(texts.Get(ReadOnlySpan<char>.Empty)).IsEqualTo("");
    }

    [Test]
    public async Task Past_Its_Capacity_The_Least_Recently_Used_Text_Is_Made_Again()
    {
        var texts = new RecentTexts(capacity: 2);
        string one = texts.Get("one"), two = texts.Get("two");
        // A hit keeps "one": "two" is now the least recently used.
        await Assert.That(texts.Get("one")).IsSameReferenceAs(one);
        texts.Get("three");

        await Assert.That(texts.Get("one")).IsSameReferenceAs(one);
        await Assert.That(texts.Get("two")).IsNotSameReferenceAs(two);
        await Assert.That(() => new RecentTexts(0)).Throws<ArgumentOutOfRangeException>();
    }
}
