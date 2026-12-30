using System.Text.RegularExpressions;

namespace OnaPlotter.Tests;

/// <summary>
/// The app logs through <c>ILogger</c>, never through <c>Console</c>, so
/// every line has a level. In Blazor WebAssembly a write to
/// <c>Console.Error</c> also shows Blazor's "An unhandled error has
/// occurred" bar over a page that may have handled the failure; see
/// <see cref="OnaPlotter.HandledErrorLogging"/>.
/// Scans <see cref="AppSources"/>, with comments stripped so prose may
/// name the API.
/// </summary>
public class NoConsoleInAppSourceTests
{
    // Any member of Console: "Console.WriteLine(", "System.Console.Error", but not "[Console]" in a text.
    private static readonly Regex ConsoleUse = new(@"\bConsole\s*\.\s*\w+", RegexOptions.Compiled);

    private static IEnumerable<string> ConsoleUses(string source) =>
        ConsoleUse.Matches(AppSources.StripComments(source)).Select(m => m.Value);

    [Test]
    public async Task AppSources_NeverWriteToTheConsole()
    {
        await Assert.That(AppSources.Using(ConsoleUse)).IsEmpty()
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
