using System.Text.RegularExpressions;

namespace OnaPlotter.Tests;

/// <summary>The stylesheets that belong to one component, X.razor.css. Their
/// rules reach only the elements that X.razor itself writes.</summary>
public class ScopedCssTests
{
    // "@media (...) { .a, .b ::deep .c { ... } }" -> "@media (...) ", " .a, .b ::deep .c "
    private static readonly Regex RuleHead = new(@"[^{};]+(?=\{)", RegexOptions.Compiled);

    // ".topbar-icon-btn:hover" -> "topbar-icon-btn"; not the ".5" of "12.5%"
    private static readonly Regex ClassName = new(@"\.(?<name>[A-Za-z][\w-]*)", RegexOptions.Compiled);

    private static readonly Regex RazorComment = new(@"@\*.*?\*@", RegexOptions.Singleline | RegexOptions.Compiled);

    [Test]
    public async Task EveryClassAComponentsSheetStyles_StandsInThatComponent()
    {
        var sheets = Directory.GetFiles(RepoFiles.PathOf("OnaPlotter", "Components"), "*.razor.css", SearchOption.AllDirectories);
        await Assert.That(sheets).IsNotEmpty();

        var lost = sheets.SelectMany(sheet =>
        {
            string markup = RazorComment.Replace(File.ReadAllText(sheet[..^".css".Length]), "");
            return ScopedClasses(AppCss.WithoutComments(File.ReadAllText(sheet)))
                .Where(name => !Regex.IsMatch(markup, $@"(?<![\w-]){name}(?![\w-])"))
                .Select(name => $".{name} in {Path.GetFileName(sheet)}");
        });

        await Assert.That(lost).IsEmpty().Because("the rule matches nothing: it belongs in css/parts, or in the component that has the class");
    }

    /// <summary>The classes an element of the component must have: those of the
    /// last part of a selector, or of the part before ::deep.</summary>
    private static IEnumerable<string> ScopedClasses(string css) =>
        RuleHead.Matches(css).Select(m => m.Value.Trim())
            .Where(head => !head.StartsWith('@'))
            .SelectMany(head => head.Split(','))
            .Select(selector => selector.Split("::deep")[0].Split([' ', '\n', '>', '+', '~'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault(""))
            .SelectMany(part => ClassName.Matches(part).Select(m => m.Groups["name"].Value))
            .Distinct();
}
