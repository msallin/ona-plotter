using System.Text;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Utilities;

public class ImportTextTests
{
    [Test]
    [Arguments("<?xml version=\"1.0\" encoding=\"ISO-8859-1\"?><gpx/>")]
    [Arguments("<?xml version='1.0' encoding = 'latin1' standalone='yes'?><gpx/>")]
    [Arguments("<?xml version=\"1.0\"\n encoding=\"windows-1252\"?><gpx/>")]
    public async Task AFileThatSaysItIsLatin1_IsReadAsThat(string head) =>
        await Assert.That(await ReadAsync(Encoding.Latin1.GetBytes(head + "Sète"))).IsEqualTo(head + "Sète");

    [Test]
    [Arguments("windows-1252")]
    [Arguments("ISO-8859-1")]
    [Arguments("latin1")]
    public async Task ThePunctuationOfWindows1252_IsReadAsBrowsersReadIt(string declared)
    {
        string head = $"<?xml version=\"1.0\" encoding=\"{declared}\"?><gpx><wpt><name>";
        const string Tail = "</name></wpt></gpx>";
        byte[] range = [.. Enumerable.Range(0x7F, 34).Select(b => (byte)b)];

        string read = await ReadAsync([.. Encoding.Latin1.GetBytes(head), .. range, .. Encoding.Latin1.GetBytes(Tail)]);

        // The five codes windows-1252 leaves unused stay, as do the neighbours of the range.
        await Assert.That(read).IsEqualTo(head
            + "\u007F\u20AC\u0081\u201A\u0192\u201E\u2026\u2020\u2021\u02C6\u2030\u0160\u2039\u0152\u008D\u017D\u008F"
            + "\u0090\u2018\u2019\u201C\u201D\u2022\u2013\u2014\u02DC\u2122\u0161\u203A\u0153\u009D\u017E\u0178\u00A0"
            + Tail);
    }

    [Test]
    [Arguments("<?xml version=\"1.0\" encoding=\"UTF-8\"?><gpx/>")]
    [Arguments("<?xml version=\"1.0\"?><gpx/>")]
    [Arguments("<?xml version=\"1.0\" encoding=\"koi8-r\"?><gpx/>")]
    // Only the declaration of the file itself says how it is written.
    [Arguments("<?xml version=\"1.0\"?><gpx encoding=\"latin1\"/>")]
    [Arguments("<gpx><desc> encoding=\"latin1\"</desc></gpx>")]
    [Arguments("")]
    // A control character of UTF-8 is no punctuation of windows-1252.
    [Arguments("<gpx><desc>\u0085</desc></gpx>")]
    public async Task AnyOtherFile_IsReadAsUtf8(string head) =>
        await Assert.That(await ReadAsync(Encoding.UTF8.GetBytes(head + "Sète"))).IsEqualTo(head + "Sète");

    [Test]
    [Arguments("utf-8")]
    [Arguments("utf-16")]
    public async Task AByteOrderMark_CountsBeforeTheDeclaration(string encoding)
    {
        const string Text = "<?xml version=\"1.0\" encoding=\"ISO-8859-1\"?><gpx/>Sète";
        var marked = Encoding.GetEncoding(encoding);

        await Assert.That(await ReadAsync([.. marked.GetPreamble(), .. marked.GetBytes(Text)])).IsEqualTo(Text);
    }

    private static Task<string> ReadAsync(byte[] file) => ImportText.ReadAsync(new MemoryStream(file), CancellationToken.None);
}
