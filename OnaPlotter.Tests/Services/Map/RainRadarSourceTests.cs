using System.Net;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>What <see cref="RainRadarSource"/> makes of RainViewer's
/// index.</summary>
public class RainRadarSourceTests
{
    private readonly RecordingLogger<RainRadarSource> _log = new();

    private Task<RainRadarFrame?> ReadAsync(Func<HttpRequestMessage, HttpResponseMessage> answer, CancellationToken ct = default) =>
        new RainRadarSource(ApiTestHelpers.MockClient(answer), _log).ReadNewestAsync(ct);

    private Task<RainRadarFrame?> ReadAsync(string index, HttpStatusCode status = HttpStatusCode.OK) =>
        ReadAsync(_ => new HttpResponseMessage(status) { Content = new StringContent(index) });

    private static string Index(string past, string host = "\"https://tiles.example\"") =>
        $$$"""{"version":"2.0","host":{{{host}}},"radar":{"past":{{{past}}},"nowcast":[]}}""";

    private static readonly RainRadarFrame Newest =
        new("https://tiles.example/v2/radar/new/256/{z}/{x}/{y}/2/1_1.png", new DateTime(2026, 12, 29, 15, 20, 0, DateTimeKind.Utc));

    [Test]
    public async Task The_Newest_Picture_Is_Read_Whatever_The_Order_And_Nothing_Is_Told_Of_The_Boat()
    {
        HttpRequestMessage? asked = null;
        var frame = await ReadAsync(request =>
        {
            asked = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Index("""
                    [{"time":1798556400,"path":"/v2/radar/older"},{"time":1798557600,"path":"/v2/radar/new"},{"time":1798557000,"path":"/v2/radar/old"}]
                    """)),
            };
        });

        await Assert.That(frame).IsEqualTo(Newest);
        await Assert.That(asked!.RequestUri!.ToString()).IsEqualTo(RainRadarSource.IndexUrl);
        await Assert.That(asked.Headers).IsEmpty();
        await Assert.That(_log.Entries).IsEmpty();
    }

    [Test]
    public async Task Of_Two_Entries_Of_One_Time_The_First_Stands()
    {
        var frame = await ReadAsync(Index("""[{"time":1798557600,"path":"/v2/radar/new"},{"time":1798557600,"path":"/v2/radar/again"}]"""));
        await Assert.That(frame).IsEqualTo(Newest);
    }

    [Test]
    public async Task The_Last_Second_There_Is_Is_Still_A_Time()
    {
        var frame = await ReadAsync(Index("""[{"time":253402300799,"path":"/v2/radar/new"}]"""));
        await Assert.That(frame!.TimeUtc.Year).IsEqualTo(9999);
    }

    [Test]
    [Arguments("""{"time":1798558200}""")]
    [Arguments("""{"time":1798558200,"path":7}""")]
    [Arguments("""{"time":1798558200,"path":"@elsewhere.example"}""")]
    [Arguments("""{"path":"/v2/radar/x"}""")]
    [Arguments("""{"time":"1798558200","path":"/v2/radar/x"}""")]
    [Arguments("""{"time":1798558200.5,"path":"/v2/radar/x"}""")]
    [Arguments("""{"time":999999999999999,"path":"/v2/radar/x"}""")]
    [Arguments("null")]
    public async Task An_Entry_That_Cannot_Be_Read_Is_Passed_Over(string entry)
    {
        await Assert.That(await ReadAsync(Index($$"""[{"time":1798557600,"path":"/v2/radar/new"},{{entry}}]"""))).IsEqualTo(Newest);
    }

    public static IEnumerable<string> Unusable()
    {
        const string past = """[{"time":1798557600,"path":"/v2/radar/new"}]""";
        yield return Index("[]");
        yield return Index("{}");
        yield return Index(past, "null");
        yield return Index(past, "\"http://tiles.example\"");
        yield return Index(past, "\"tiles.example\"");
        yield return """{"radar":{"past":[{"time":1798557600,"path":"/v2/radar/new"}]}}""";
        yield return """{"host":"https://tiles.example"}""";
        yield return "[]";
        yield return "null";
        yield return "<html>";
    }

    [Test]
    [MethodDataSource(nameof(Unusable))]
    public async Task An_Index_Without_A_Usable_Picture_Is_A_Logged_Failure(string index)
    {
        await Assert.That(await ReadAsync(index)).IsNull();
        await Assert.That(_log.Entries.Single().Level).IsEqualTo(LogLevel.Warning);
    }

    [Test]
    public async Task No_Answer_And_An_Error_Are_Logged_Failures()
    {
        await Assert.That(await ReadAsync(_ => throw new HttpRequestException("no internet"))).IsNull();
        await Assert.That(await ReadAsync("", HttpStatusCode.InternalServerError)).IsNull();
        await Assert.That(_log.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(2);
    }

    [Test]
    public async Task A_Cancel_Is_No_Failure()
    {
        await Assert.That(() => ReadAsync(_ => throw new OperationCanceledException(), new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(_log.Entries).IsEmpty();
    }
}
