using System.Text;
using System.Text.RegularExpressions;

namespace OnaPlotter.Utilities;

/// <summary>Reads the text of a file for <see cref="ResourceImporter"/>.</summary>
internal static partial class ImportText
{
    // Far more than an XML declaration takes.
    private const int MaxDeclarationBytes = 256;

    // What windows-1252 has from 0x80 to 0x9F, where Latin-1 has control
    // characters. The five codes it leaves unused stay those.
    private const string Windows1252From80 =
        "\u20AC\u0081\u201A\u0192\u201E\u2026\u2020\u2021\u02C6\u2030\u0160\u2039\u0152\u008D\u017D\u008F" +
        "\u0090\u2018\u2019\u201C\u201D\u2022\u2013\u2014\u02DC\u2122\u0161\u203A\u0153\u009D\u017E\u0178";

    /// <summary>
    /// The text of <paramref name="file"/>: as its byte order mark says, else
    /// as its XML declaration does when that names windows-1252 or Latin-1
    /// (older chartplotters and PC programs write them), else as UTF-8. Either
    /// name is read as windows-1252, as browsers do: files that say Latin-1
    /// hold its punctuation too.
    /// <para>
    /// Not left to an XML reader over the bytes: that refuses a whole file for
    /// one stray byte, which here damages one name.
    /// </para>
    /// </summary>
    public static async Task<string> ReadAsync(Stream file, CancellationToken ct)
    {
        using var bytes = new MemoryStream();
        await file.CopyToAsync(bytes, ct);
        var start = bytes.GetBuffer().AsSpan(0, (int)Math.Min(bytes.Length, MaxDeclarationBytes));
        bool singleByte = SingleByteDeclaration.IsMatch(Encoding.Latin1.GetString(start));
        bytes.Position = 0;
        using var reader = new StreamReader(bytes, singleByte ? Encoding.Latin1 : Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);
        string text = reader.ReadToEnd();
        // A declaration that matched had no byte order mark before it, so the
        // text is the bytes read as Latin-1.
        return singleByte ? AsWindows1252(text) : text;
    }

    private static string AsWindows1252(string latin1) =>
        string.Create(latin1.Length, latin1, static (chars, source) =>
        {
            for (int i = 0; i < chars.Length; i++)
                chars[i] = source[i] is >= '\u0080' and <= '\u009F' ? Windows1252From80[source[i] - 0x80] : source[i];
        });

    [GeneratedRegex("""^<\?xml\s[^>]*?\sencoding\s*=\s*["'](iso-8859-1|latin1|windows-1252)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SingleByteDeclaration { get; }
}
