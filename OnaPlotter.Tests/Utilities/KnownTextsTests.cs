using System.Text;
using System.Text.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Utilities;

/// <summary>Each case has a table of its own, so no other test takes its
/// slots.</summary>
public class KnownTextsTests
{
    // The token as it stands in a document, quotes and escapes included.
    private static string? Read(KnownTexts texts, string token)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(token));
        reader.Read();
        return texts.Read(ref reader);
    }

    [Test]
    [Arguments("\"navigation.position\"", "navigation.position")]
    [Arguments("\"\"", "")]
    public async Task ATextReadAgain_IsTheSameString(string token, string expected)
    {
        var texts = new KnownTexts();

        var first = Read(texts, token);

        await Assert.That(first).IsEqualTo(expected);
        await Assert.That(Read(texts, token)).IsSameReferenceAs(first);
    }

    // Far more texts than slots, so many land on a taken one.
    [Test]
    public async Task TextsThatShareASlot_EachReadRight()
    {
        var texts = new KnownTexts();
        var expected = Enumerable.Range(0, 5000).Select(i => $"vessels.{i}").ToArray();

        for (var round = 0; round < 2; round++)
        {
            var read = expected.Select(t => Read(texts, $"\"{t}\"")!).ToArray();

            await Assert.That(read.SequenceEqual(expected)).IsTrue();
        }
    }

    [Test]
    [Arguments("\"a\\\\b \\u0041\"", "a\\b A")]
    [Arguments("\"Bj\u00f8rn \u26f5\"", "Bj\u00f8rn \u26f5")]
    public async Task EscapedAndNonAsciiTexts_ReadRight_EveryTime(string token, string expected)
    {
        var texts = new KnownTexts();

        await Assert.That(Read(texts, token)).IsEqualTo(expected);
        await Assert.That(Read(texts, token)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(128, true)]
    [Arguments(129, false)]
    public async Task ATextIsKeptUpTo128Bytes(int length, bool kept)
    {
        var texts = new KnownTexts();
        var text = new string('a', length);

        var first = Read(texts, $"\"{text}\"");
        var second = Read(texts, $"\"{text}\"");

        await Assert.That(second).IsEqualTo(text);
        await Assert.That(ReferenceEquals(first, second)).IsEqualTo(kept);
    }

    [Test]
    [Arguments("null")]
    [Arguments("7")]
    [Arguments("\"\\ud800\"")]
    public async Task WhatIsNoText_ReadsAsNull(string token)
    {
        await Assert.That(Read(new KnownTexts(), token)).IsNull();
    }
}
