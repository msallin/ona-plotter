using System.Text.RegularExpressions;

namespace OnaPlotter.Tests;

/// <summary>
/// The app logs through <c>ILogger</c>, never through <c>Console</c>, so
/// every line has a level. In Blazor WebAssembly a write to
/// <c>Console.Error</c> also shows Blazor's "An unhandled error has
/// occurred" bar over a page that may have handled the failure; see
/// <see cref="OnaPlotter.Services.HandledErrorLogging"/>.
/// Scans the C# and Razor sources under <c>OnaPlotter/</c> (build
/// output excluded), with comments stripped so prose may name the API.
/// </summary>
public class NoConsoleInAppSourceTests
{
    private static readonly string AppRoot = RepoFiles.PathOf("OnaPlotter");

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

    // Any member of Console: "Console.WriteLine(", "System.Console.Error", but not "[Console]" in a text.
    private static readonly Regex ConsoleUse = new(@"\bConsole\s*\.\s*\w+", RegexOptions.Compiled);

    private static IEnumerable<string> ConsoleUses(string source) =>
        ConsoleUse.Matches(StripComments(source)).Select(m => m.Value);

    [Test]
    public async Task AppSources_NeverWriteToTheConsole()
    {
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(AppRoot, "*.*", SearchOption.AllDirectories))
        {
            if (!file.EndsWith(".cs", StringComparison.Ordinal) && !file.EndsWith(".razor", StringComparison.Ordinal)) continue;
            var rel = Path.GetRelativePath(AppRoot, file);
            var top = rel.Split(Path.DirectorySeparatorChar)[0];
            if (top is "bin" or "obj") continue;
            if (ConsoleUses(File.ReadAllText(file)).Any()) offenders.Add(rel);
        }

        await Assert.That(Directory.Exists(Path.Combine(AppRoot, "Components"))).IsTrue();
        await Assert.That(offenders).IsEmpty()
            .Because("log with an ILogger; Console.Error also raises Blazor's error bar");
    }

    [Test]
    [Arguments("var u = \"http://sk.local\"; System.Console.Error.WriteLine(u);", 1)]
    [Arguments("@code { void F() => Console . WriteLine(); } @* Console.Error in markup *@", 1)]
    [Arguments("/* Console.Error\n   spans lines */ // Console.WriteLine is banned", 0)]
    [Arguments("var u = \"http://a\"; // Console.Error in a comment", 0)]
    [Arguments("var p = @\"C:\\x\\\"; Console.WriteLine(p); // \"", 1)]
    [Arguments("var c = '\"'; Console.WriteLine(c); // \"", 1)]
    public async Task Scanner_SeesCodeAndSkipsComments(string source, int uses)
    {
        await Assert.That(ConsoleUses(source).Count()).IsEqualTo(uses);
    }
}
