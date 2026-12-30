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
    [Arguments("<?xml version=\"1.0\" encoding=\"UTF-8\"?><gpx/>")]
    [Arguments("<?xml version=\"1.0\"?><gpx/>")]
    [Arguments("<?xml version=\"1.0\" encoding=\"koi8-r\"?><gpx/>")]
    // Only the declaration of the file itself says how it is written.
    [Arguments("<?xml version=\"1.0\"?><gpx encoding=\"latin1\"/>")]
    [Arguments("<gpx><desc> encoding=\"latin1\"</desc></gpx>")]
    [Arguments("")]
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
