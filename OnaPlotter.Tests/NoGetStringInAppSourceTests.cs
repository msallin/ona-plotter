using System.Text.RegularExpressions;

namespace OnaPlotter.Tests;

/// <summary>
/// The <c>GetString()</c> of <c>JsonElement</c> and <c>Utf8JsonReader</c>
/// throws for half a surrogate pair, which costs the whole delta or answer
/// around it. The app reads texts with <c>TextOrNull</c> and <c>TextOf</c>
/// (<see cref="OnaPlotter.Utilities.JsonElementExtensions"/>).
/// </summary>
public class NoGetStringInAppSourceTests
{
    private static readonly Regex GetString = new(@"\.\s*GetString\s*\(\s*\)", RegexOptions.Compiled);

    [Test]
    public async Task AppSources_ReadTextsOnlyThroughTheSafeReaders()
    {
        // The readers' own file has them, which also shows that the scan finds them.
        await Assert.That(AppSources.Using(GetString)).IsEquivalentTo(["Utilities/JsonElementExtensions.cs"]);
    }
}
