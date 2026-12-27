using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// What <see cref="GpxWriter"/> drops from a text before it goes into a file.
/// The documents it writes are pinned in <see cref="GpxContractTests"/>.
/// </summary>
public class GpxWriterTests
{
    [Test]
    [Arguments("plain", "plain")]
    [Arguments("tab\tcr\rlf\n", "tab\tcr\rlf\n")]
    [Arguments("a\u0000b\u001Fc", "abc")]
    [Arguments("emoji \uD83D\uDE00 kept", "emoji \uD83D\uDE00 kept")]
    [Arguments("\uFFFE\uFFFF", "")]
    [Arguments("", "")]
    public async Task XmlText_DropsOnlyXmlInvalidCharacters(string input, string expected)
    {
        await Assert.That(GpxWriter.XmlText(input)).IsEqualTo(expected);
    }

    // Not [Arguments] rows: attribute strings are stored as UTF-8, which
    // cannot hold half a surrogate pair.
    [Test]
    public async Task XmlText_Drops_Half_A_Surrogate_Pair()
    {
        await Assert.That(GpxWriter.XmlText("lone \uD83D high")).IsEqualTo("lone  high");
        await Assert.That(GpxWriter.XmlText("lone \uDE00 low")).IsEqualTo("lone  low");
        await Assert.That(GpxWriter.XmlText("end \uD83D")).IsEqualTo("end ");
    }
}
