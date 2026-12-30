using System.Text.RegularExpressions;

namespace OnaPlotter.Tests;

/// <summary>
/// The app's stylesheet, its parts in the order app.css imports them, for the
/// tests that hold code and rules together. Its comments are gone, so that a
/// test never finds what only a comment says.
/// </summary>
internal static class AppCss
{
    // "/* ... */", over any number of lines.
    private static readonly Regex Comment = new(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.Compiled);

    // A comma of a selector list, not one inside ":is(.a, .b)".
    private static readonly Regex ListComma = new(@",(?![^(]*\))", RegexOptions.Compiled);

    // "font-size: 11px;" -> name "font-size", value "11px".
    private static readonly Regex Declaration = new(@"(?<![\w-])(?<name>[\w-]+)\s*:\s*(?<value>[^;]+?)\s*(?:;|$)", RegexOptions.Compiled);

    // "@import './parts/hud.css';" -> "./parts/hud.css"
    private static readonly Regex Import = new(@"@import '(?<part>[^']+)';", RegexOptions.Compiled);

    public static string Text { get; } = WithoutComments(Import.Replace(Read("app.css"), m => Read(m.Groups["part"].Value)));

    /// <summary>The rules outside every at-rule, in the sheet's order: each
    /// selector of a list with its body.</summary>
    public static IReadOnlyList<(string Selector, string Body)> Rules { get; } = TopLevelRules(Text);

    private static string Read(string path) => RepoFiles.Read("OnaPlotter", "wwwroot", "css", path);

    public static string WithoutComments(string source) => Comment.Replace(source, "");

    /// <summary>The body of the rules with exactly this selector, alone or in
    /// a list. A selector no rule has throws: the rule was renamed.</summary>
    public static string RuleBody(string selector)
    {
        var bodies = Rules.Where(r => r.Selector == selector).Select(r => r.Body).ToList();
        return bodies.Count > 0
            ? string.Join(';', bodies)
            : throw new InvalidOperationException($"app.css has no rule for {selector}");
    }

    /// <summary>What the rules with these selectors declare, a later selector
    /// over an earlier one.</summary>
    public static Dictionary<string, string> Declarations(params string[] selectors)
    {
        var declarations = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string selector in selectors)
        foreach (Match d in Declaration.Matches(RuleBody(selector)))
            declarations[d.Groups["name"].Value] = d.Groups["value"].Value;
        return declarations;
    }

    private static List<(string, string)> TopLevelRules(string css)
    {
        var rules = new List<(string, string)>();
        int depth = 0, start = 0, open = 0;
        for (int i = 0; i < css.Length; i++)
        {
            if (css[i] == '{' && depth++ == 0) open = i;
            else if (css[i] == '}' && --depth == 0)
            {
                string head = css[start..open].Trim();
                if (!head.StartsWith('@'))
                    rules.AddRange(ListComma.Split(head).Select(s => (s.Trim(), css[(open + 1)..i])));
                start = i + 1;
            }
            else if (css[i] == ';' && depth == 0) start = i + 1;
        }
        return rules;
    }
}
