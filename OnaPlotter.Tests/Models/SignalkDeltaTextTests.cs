using System.Text;
using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Tests.Models;

/// <summary>
/// A delta's context, <c>$source</c> and path: a repeated one is one string,
/// and one that is no text reads as null, except the context. A null context
/// counts as own vessel, so one that can't be read fails the frame.
/// </summary>
public class SignalkDeltaTextTests
{
    private static SignalkDelta Read(string json) =>
        JsonSerializer.Deserialize(json, OnaJsonContext.Default.SignalkDelta)!;

    [Test]
    [Arguments("7")]
    [Arguments("true")]
    [Arguments("{}")]
    [Arguments("[]")]
    [Arguments("\"\\ud800\"")]
    public async Task AContextThatIsNoText_FailsTheFrame(string context)
    {
        var json = $$"""{"context":{{context}},"updates":[]}""";

        await Assert.That(() => Read(json)).Throws<JsonException>();
    }

    [Test]
    [Arguments("""{"context":null,"updates":[]}""")]
    [Arguments("""{"updates":[]}""")]
    public async Task ANullOrMissingContext_ReadsAsNull(string json)
    {
        await Assert.That(Read(json).Context).IsNull();
    }

    [Test]
    [Arguments("7")]
    [Arguments("true")]
    [Arguments("{}")]
    [Arguments("[1]")]
    [Arguments("null")]
    [Arguments("\"\\ud800\"")]
    public async Task ASourceOrPathThatIsNoText_ReadsAsNull_AndCostsNoNeighbour(string text)
    {
        var json = $$"""{"updates":[{"$source":{{text}},"values":[{"path":{{text}},"value":2}]}],"context":"c"}""";

        var delta = Read(json);

        var update = delta.Updates![0];
        await Assert.That(update.Source).IsNull();
        await Assert.That(update.Values![0].Path).IsNull();
        await Assert.That(update.Values[0].Value.IsNull).IsFalse();
        await Assert.That(delta.Context).IsEqualTo("c");
    }

    // One byte that no UTF-8 text has, in place of the '?'.
    private static byte[] WithRawByte(string json)
    {
        var utf8 = Encoding.UTF8.GetBytes(json);
        utf8[Array.IndexOf(utf8, (byte)'?')] = 0xFF;
        return utf8;
    }

    [Test]
    public async Task AContextOfInvalidUtf8_FailsTheFrame()
    {
        var utf8 = WithRawByte("""{"context":"vessels.?","updates":[]}""");

        await Assert.That(() => JsonSerializer.Deserialize(utf8, OnaJsonContext.Default.SignalkDelta))
            .Throws<JsonException>();
    }

    [Test]
    public async Task APathOfInvalidUtf8_ReadsAsNull_AndCostsNoNeighbour()
    {
        var utf8 = WithRawByte("""{"updates":[{"values":[{"path":"a.?","value":2}]}],"context":"c"}""");

        var delta = JsonSerializer.Deserialize(utf8, OnaJsonContext.Default.SignalkDelta)!;

        var value = delta.Updates![0].Values![0];
        await Assert.That(value.Path).IsNull();
        await Assert.That(value.Value.IsNull).IsFalse();
        await Assert.That(delta.Context).IsEqualTo("c");
    }

    // The tables are shared and seeded per process: two names can land in one
    // slot and push each other out, so one of several has to stay.
    [Test]
    public async Task ARepeatedContextSourceAndPath_AreOneStringEach()
    {
        var pairs = Enumerable.Range(0, 10).Select(i =>
        {
            var json = $$"""{"context":"vessels.repeated{{i}}","updates":[{"$source":"repeated.source{{i}}","values":[{"path":"repeated.path{{i}}","value":1}]}]}""";
            return (First: Read(json), Second: Read(json));
        }).ToArray();

        await Assert.That(pairs.Any(p => ReferenceEquals(p.First.Context, p.Second.Context))).IsTrue();
        await Assert.That(pairs.Any(p => ReferenceEquals(p.First.Updates![0].Source, p.Second.Updates![0].Source))).IsTrue();
        await Assert.That(pairs.Any(p => ReferenceEquals(
            p.First.Updates![0].Values![0].Path, p.Second.Updates![0].Values![0].Path))).IsTrue();
    }
}
