using System.Text.RegularExpressions;

namespace OnaPlotter.Tests;

/// <summary>The C# and Razor sources under <c>OnaPlotter/</c>, for the tests
/// that keep a call out of them.</summary>
internal static class AppSources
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

    public static string StripComments(string source) =>
        CommentsOrLiterals.Replace(source, m => m.Groups["literal"].Success ? m.Value : "");

    /// <summary>The files, by their path below <c>OnaPlotter/</c>, whose code
    /// has a match of <paramref name="call"/>; build output is left out.</summary>
    public static List<string> Using(Regex call)
    {
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(AppRoot, "*.*", SearchOption.AllDirectories))
        {
            if (!file.EndsWith(".cs", StringComparison.Ordinal) && !file.EndsWith(".razor", StringComparison.Ordinal)) continue;
            var relative = Path.GetRelativePath(AppRoot, file).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Split('/')[0] is "bin" or "obj") continue;
            if (call.IsMatch(StripComments(File.ReadAllText(file)))) found.Add(relative);
        }
        return found;
    }
}
