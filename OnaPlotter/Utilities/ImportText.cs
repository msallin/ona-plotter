using System.Text;
using System.Text.RegularExpressions;

namespace OnaPlotter.Utilities;

/// <summary>Reads the text of a file for <see cref="ResourceImporter"/>.</summary>
internal static partial class ImportText
{
    // Far more than an XML declaration takes.
    private const int MaxDeclarationBytes = 256;

    /// <summary>
    /// The text of <paramref name="file"/>: as its byte order mark says, else
    /// as its XML declaration does when that names Latin-1 (older chartplotters
    /// and PC programs write it), else as UTF-8.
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
        var encoding = Latin1Declaration.IsMatch(Encoding.Latin1.GetString(start)) ? Encoding.Latin1 : Encoding.UTF8;
        bytes.Position = 0;
        using var reader = new StreamReader(bytes, encoding, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    // windows-1252 is Latin-1 but for some punctuation.
    [GeneratedRegex("""^<\?xml\s[^>]*?\sencoding\s*=\s*["'](iso-8859-1|latin1|windows-1252)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Latin1Declaration { get; }
}
