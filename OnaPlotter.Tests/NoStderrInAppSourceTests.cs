using System.Text.RegularExpressions;

namespace OnaPlotter.Tests;

/// <summary>
/// Keeps stderr out of the app. In Blazor WebAssembly any write to
/// <c>Console.Error</c> goes to the runtime's error hook, which shows
/// Blazor's "An unhandled error has occurred" bar over a page that may
/// have handled the failure. Handled errors go through
/// <see cref="OnaPlotter.Services.HandledErrorLogging"/> instead.
/// Scans the C# and Razor sources under <c>OnaPlotter/</c> (build
/// output excluded), with comments stripped so prose may name the API.
/// </summary>
public class NoStderrInAppSourceTests
{
    private static readonly string AppRoot = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "OnaPlotter"));

    // Comments in C# and Razor: "// ..." to the end of the line (also
    // "///" docs), "/* ... */" and "@* ... *@", multi-line included.
    // String and char literals are matched first and kept, so a "//"
    // inside one ("http://...") does not hide the rest of its line.
    // Input:  "x(\"http://a\"); Console.Error.WriteLine(); // note"
    // Output: "x(\"http://a\"); Console.Error.WriteLine(); "
    // Limitation: raw string literals (""" ... """) and quotes nested in
    // an interpolation hole are not parsed; the app sources use neither
    // around comments, and a misparse can only hide code after them.
    private static readonly Regex CommentsOrLiterals = new(
        @"(?<literal>@""(?:""""|[^""])*""|""(?:\\.|[^""\\\n])*""|'(?:\\.|[^'\\\n])')"
        + @"|@\*.*?\*@|/\*.*?\*/|//[^\n]*",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static string StripComments(string source) =>
        CommentsOrLiterals.Replace(source, m => m.Groups["literal"].Success ? m.Value : "");

    // A stderr write: Console.Error (any member) or the raw stream.
    // Matches "Console.Error.WriteLine(", "System.Console.Error", "Console.OpenStandardError()".
    private static readonly Regex Stderr = new(
        @"\bConsole\s*\.\s*(Error|OpenStandardError)\b", RegexOptions.Compiled);

    internal static IEnumerable<string> StderrUses(string source) =>
        Stderr.Matches(StripComments(source)).Select(m => m.Value);

    [Test]
    public async Task AppSources_NeverWriteToStderr()
    {
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(AppRoot, "*.*", SearchOption.AllDirectories))
        {
            if (!file.EndsWith(".cs", StringComparison.Ordinal) && !file.EndsWith(".razor", StringComparison.Ordinal)) continue;
            var rel = Path.GetRelativePath(AppRoot, file);
            var top = rel.Split(Path.DirectorySeparatorChar)[0];
            if (top is "bin" or "obj") continue;
            if (StderrUses(File.ReadAllText(file)).Any()) offenders.Add(rel);
        }

        await Assert.That(Directory.Exists(Path.Combine(AppRoot, "Components"))).IsTrue();
        await Assert.That(offenders).IsEmpty()
            .Because("stderr raises Blazor's error UI; log handled errors with ILogger.LogHandledError");
    }

    [Test]
    [Arguments("Console.Error.WriteLine(\"x\");")]
    [Arguments("System.Console.Error.Write(x);")]
    [Arguments("var w = Console.Error;")]
    [Arguments("using var s = Console.OpenStandardError();")]
    [Arguments("@code { void F() => Console . Error.WriteLine(); }")]
    [Arguments("var u = \"http://sk.local\"; Console.Error.WriteLine(u);")]
    [Arguments("var u = @\"C:\\x\\\"; Console.Error.WriteLine(u); // done")]
    [Arguments("var c = '/'; var d = '/'; Console.Error.WriteLine();")]
    public async Task Scanner_FindsStderrWrites(string source)
    {
        await Assert.That(StderrUses(source).Count()).IsEqualTo(1);
    }

    [Test]
    [Arguments("// Console.Error is banned")]
    [Arguments("/// <see cref=\"Console.Error\"/>")]
    [Arguments("/* Console.Error\n   spans lines */")]
    [Arguments("@* Console.Error in Razor markup *@")]
    [Arguments("Console.WriteLine(\"stdout is fine\");")]
    [Arguments("logger.LogError(ex, \"ConsoleErrors\");")]
    [Arguments("var u = \"http://sk.local\"; // Console.Error here is prose")]
    public async Task Scanner_IgnoresCommentsAndOtherWrites(string source)
    {
        await Assert.That(StderrUses(source)).IsEmpty();
    }
}
