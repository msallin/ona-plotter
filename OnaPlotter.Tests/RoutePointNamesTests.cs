using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the route point names written into coordinatesMeta. They become
/// NMEA 0183 waypoint ids, so every name must be non-empty, distinct and
/// free of NMEA reserved characters.
/// </summary>
public class RoutePointNamesTests
{
    [Test]
    [Arguments("WP1", true)]
    [Arguments("wp12", true)]
    [Arguments("WP007", true)]
    [Arguments("WP", false)]
    [Arguments("WP 3", false)]
    [Arguments("WP3a", false)]
    [Arguments("Buoy", false)]
    [Arguments("", false)]
    [Arguments(null, false)]
    public async Task IsGeneric(string? name, bool expected)
    {
        await Assert.That(RoutePointNames.IsGeneric(name)).IsEqualTo(expected);
    }

    [Test]
    public async Task Resolve_NullMeta_IsWp1ToWpN()
    {
        await Assert.That(RoutePointNames.Resolve(null, 3)).IsEquivalentTo(new[] { "WP1", "WP2", "WP3" });
    }

    [Test]
    public async Task Resolve_ZeroCount_IsEmpty()
    {
        await Assert.That(RoutePointNames.Resolve(null, 0).Length).IsEqualTo(0);
    }

    [Test]
    public async Task Resolve_CustomNamesKept_GenericRenumbered()
    {
        RoutePointMeta?[] meta =
        [
            new("WP7", null),       // generic -> renumbered
            new("Buoy A", "red"),   // custom -> kept
            null,                   // missing -> generic
            new("  ", null),        // blank -> generic
            new(null, "desc only"), // no name -> generic
        ];
        await Assert.That(RoutePointNames.Resolve(meta, 5))
            .IsEquivalentTo(new[] { "WP1", "Buoy A", "WP3", "WP4", "WP5" });
    }

    [Test]
    public async Task Resolve_ReservedCharactersRemoved()
    {
        RoutePointMeta?[] meta = [new(" A,B*C$D!E\\F^G~H\r\n ", null), new(",*", null), new("WP,9", null)];
        // Empty after cleaning -> generic; "WP,9" cleans to the generic "WP9" -> renumbered.
        await Assert.That(RoutePointNames.Resolve(meta, 3))
            .IsEquivalentTo(new[] { "ABCDEFGH", "WP2", "WP3" });
    }

    [Test]
    public async Task Resolve_LongName_CutToMaxLength()
    {
        // Freeboard-SK route with a sentence as point name: the NMEA
        // waypoint id must stay short.
        RoutePointMeta?[] meta = [new("Approach to Hamble Point Marina, leave the red can to starboard", null)];
        var names = RoutePointNames.Resolve(meta, 1);
        await Assert.That(names[0]).IsEqualTo("Approach to Hamb");
        await Assert.That(names[0].Length).IsEqualTo(RoutePointNames.MaxLength);
    }

    [Test]
    public async Task Resolve_NameOfExactlyMaxLength_Kept()
    {
        RoutePointMeta?[] meta = [new("ABCDEFGHIJKLMNOP", null), new("ABCDEFGHIJKLMNO", null)];
        await Assert.That(string.Join("|", RoutePointNames.Resolve(meta, 2)))
            .IsEqualTo("ABCDEFGHIJKLMNOP|ABCDEFGHIJKLMNO");
    }

    [Test]
    public async Task Resolve_CutEndingInSpace_Trimmed()
    {
        // 16th character is a space: no trailing blank in the id.
        RoutePointMeta?[] meta = [new("North Cardinal 1 Bravo", null)];
        await Assert.That(RoutePointNames.Resolve(meta, 1)[0]).IsEqualTo("North Cardinal 1");
        RoutePointMeta?[] meta2 = [new("North Cardinal  Bravo", null)];
        await Assert.That(RoutePointNames.Resolve(meta2, 1)[0]).IsEqualTo("North Cardinal");
    }

    [Test]
    public async Task Resolve_NonAsciiAndControlCharactersDropped()
    {
        RoutePointMeta?[] meta = [new("Bøje\tNord\u0007", null), new("Ærø", null), new("Café\u007F", null)];
        // "Ærø" keeps only "r"; DEL (0x7F) is dropped too.
        await Assert.That(string.Join("|", RoutePointNames.Resolve(meta, 3)))
            .IsEqualTo("BjeNord|r|Caf");
    }

    [Test]
    public async Task Resolve_OnlyNonAscii_FallsBackToGeneric()
    {
        RoutePointMeta?[] meta = [new("Ø", null), new("北", null)];
        await Assert.That(string.Join("|", RoutePointNames.Resolve(meta, 2))).IsEqualTo("WP1|WP2");
    }

    [Test]
    public async Task Resolve_GenericAfterCleaning_Renumbered()
    {
        // "WP5ø" -> "WP5" is generic -> numbered by position.
        RoutePointMeta?[] meta = [new("WP5ø", null)];
        await Assert.That(RoutePointNames.Resolve(meta, 1)[0]).IsEqualTo("WP1");
    }

    [Test]
    public async Task Resolve_DuplicateAfterTruncation_FallsBackToGeneric()
    {
        RoutePointMeta?[] meta =
        [
            new("Approach to Hamble east", null),
            new("Approach to Hamble west", null),
        ];
        await Assert.That(string.Join("|", RoutePointNames.Resolve(meta, 2)))
            .IsEqualTo("Approach to Hamb|WP2");
    }

    [Test]
    public async Task Resolve_DuplicateCustomName_FallsBackToGeneric()
    {
        RoutePointMeta?[] meta = [new("Buoy", null), new("buoy", null), new("Buoy", null)];
        await Assert.That(RoutePointNames.Resolve(meta, 3))
            .IsEquivalentTo(new[] { "Buoy", "WP2", "WP3" });
    }

    [Test]
    public async Task Resolve_MetaShorterOrLongerThanCount()
    {
        RoutePointMeta?[] meta = [new("A", null)];
        await Assert.That(RoutePointNames.Resolve(meta, 3)).IsEquivalentTo(new[] { "A", "WP2", "WP3" });
        RoutePointMeta?[] longer = [new("A", null), new("B", null), new("C", null)];
        await Assert.That(RoutePointNames.Resolve(longer, 2)).IsEquivalentTo(new[] { "A", "B" });
    }

    [Test]
    public async Task Resolve_MessyMeta_NamesAreNonEmptyAndDistinct()
    {
        // Use case: a route another client wrote with repeated, blank,
        // generic-looking and reserved-character names, followed by an
        // NMEA autopilot. Every leg change must change the waypoint id.
        RoutePointMeta?[] meta =
        [
            new("WP2", null), new("WP2", null), new("Start", null), new("start", null),
            null, new("WP1", null), new("", null), new("Start,", null), new("Mark*", null), new("Mark", null),
        ];
        var names = RoutePointNames.Resolve(meta, 12);

        await Assert.That(names.Length).IsEqualTo(12);
        await Assert.That(names.All(n => n.Length > 0)).IsTrue();
        await Assert.That(names.Distinct(StringComparer.OrdinalIgnoreCase).Count()).IsEqualTo(12);
        await Assert.That(names.Any(n => n.IndexOfAny([',', '*']) >= 0)).IsFalse();
        await Assert.That(names.All(n => n.Length <= RoutePointNames.MaxLength && n.All(c => c is >= ' ' and <= '}'))).IsTrue();
    }

    [Test]
    [Arguments("Buoy A", true)]
    [Arguments("WP3", true)]
    [Arguments("Exactly 16 chars", true)]
    [Arguments("Exactly 17 chars.", false)]
    [Arguments("Buoy, A", false)]
    [Arguments("Bøje", false)]
    [Arguments(" Buoy", false)]
    [Arguments("tab\there", false)]
    [Arguments("", false)]
    public async Task IsSafe_TrueOnlyWhenWrittenUnchanged(string name, bool expected)
    {
        await Assert.That(RoutePointNames.IsSafe(name)).IsEqualTo(expected);
    }
}
