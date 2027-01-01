using System.Globalization;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>What the raw stream page makes of a message.</summary>
public class RawDeltaTests
{
    private static readonly DateTime Now = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    private static string Clock(DateTime utc) => utc.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    [Test]
    public async Task Each_Value_Of_Each_Update_Is_A_Row()
    {
        const string json = """
            {"context":"vessels.urn:mrn:imo:mmsi:244000001","updates":[
            {"$source":"n2k-gateway.7","timestamp":"2026-05-01T10:00:00.250Z","values":[
            {"path":"navigation.speedOverGround","value":3.25},{"path":"navigation.state","value":"moored"}]},
            {"$source":"nmea0183.GP","values":[{"path":"navigation.position","value":{"latitude":47.5,"longitude":8.5}}]}]}
            """;

        var rows = RawDelta.Parse(json, Now);

        await Assert.That(rows.Select(r => (r.TimeLabel, r.ContextLabel, r.SourceLabel, r.Path, r.ValueSummary))).IsEquivalentTo(new[]
        {
            (Clock(new DateTime(2026, 5, 1, 10, 0, 0, 250, DateTimeKind.Utc)), "244000001", "7", "navigation.speedOverGround", "3.25"),
            (Clock(new DateTime(2026, 5, 1, 10, 0, 0, 250, DateTimeKind.Utc)), "244000001", "7", "navigation.state", "\"moored\""),
            (Clock(Now), "244000001", "GP", "navigation.position", "{latitude, longitude}"),
        });
        await Assert.That(rows[0].Context).IsEqualTo("vessels.urn:mrn:imo:mmsi:244000001");
        await Assert.That(rows[0].Source).IsEqualTo("n2k-gateway.7");
        await Assert.That(rows.All(r => r.Json == json)).IsTrue();
        await Assert.That(rows[0].PrettyJson.ReplaceLineEndings("\n"))
            .IsEqualTo("{\n  \"path\": \"navigation.speedOverGround\",\n  \"value\": 3.25\n}");
    }

    [Test]
    [Arguments("""{"name":"signalk-server","version":"2.30.0"}""", "--")]
    [Arguments("""{"context":"vessels.self","updates":7}""", "self")]
    [Arguments("""[1,2]""", "--")]
    [Arguments(""" "Only 'instant' and 'fixed' policies supported" """, "--")]
    [Arguments("""{"context":"vessels.self","updates":[""", "--")]
    [Arguments("""{"context":"vessels.self","updates":[1]}""", "self")]
    [Arguments("", "--")]
    public async Task What_Is_No_Delta_Is_One_Row_With_Its_Text(string json, string context)
    {
        var row = RawDelta.Parse(json, Now).Single();

        await Assert.That((row.TimeLabel, row.ContextLabel, row.SourceLabel, row.Path)).IsEqualTo((Clock(Now), context, "", "(raw)"));
        await Assert.That(row.ValueSummary).IsEqualTo(json.Length <= 60 ? json : json[..59] + "…");
        await Assert.That(row.PrettyJson).IsEqualTo(json);
    }

    [Test]
    public async Task An_Update_Without_Values_Is_One_Row_With_Its_Source_And_Time()
    {
        var row = RawDelta.Parse("""
            {"context":"vessels.self","updates":[{"$source":"n2k.7","timestamp":"2026-05-01T10:00:00Z","meta":[{"path":"a","value":{}}]}]}
            """, Now).Single();

        await Assert.That((row.TimeLabel, row.ContextLabel, row.SourceLabel, row.Path))
            .IsEqualTo((Clock(new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc)), "self", "7", "(raw)"));
    }

    [Test]
    [Arguments("[]")]
    [Arguments("""[{"values":[]}]""")]
    public async Task A_Delta_With_No_Value_In_It_Has_No_Row(string updates)
    {
        await Assert.That(RawDelta.Parse($$"""{"context":"vessels.self","updates":{{updates}}}""", Now)).IsEmpty();
    }

    [Test]
    [Arguments("""{"value":1}""", "(no path)", "1")]
    [Arguments("""{"path":"a"}""", "a", "")]
    [Arguments("""{"path":"a","value":0.123456789}""", "a", "0.123457")]
    [Arguments("""{"path":"a","value":true}""", "a", "true")]
    [Arguments("""{"path":"a","value":null}""", "a", "null")]
    [Arguments("""{"path":"a","value":[1,2,3]}""", "a", "[3 items]")]
    [Arguments("""{"path":"a","value":{}}""", "a", "{}")]
    [Arguments("""{"path":"a","value":{"b":1,"c":2,"d":3,"e":4}}""", "a", "{b, c, d, e}")]
    [Arguments("""{"path":"a","value":{"b":1,"c":2,"d":3,"e":4,"f":5}}""", "a", "{b, c, d, e, …}")]
    [Arguments("""{"path":"a","value":"0123456789012345678901234567890123456789012345678901234567890"}""", "a",
        "\"01234567890123456789012345678901234567890123456789012345678…\"")]
    // As long as a line may be: whole.
    [Arguments("""{"path":"a","value":"012345678901234567890123456789012345678901234567890123456789"}""", "a",
        "\"012345678901234567890123456789012345678901234567890123456789\"")]
    [Arguments("""{"path":"a","value":"Bad \ud83d"}""", "a", "\"Bad \\ud83d\"")]
    [Arguments("""{"path":"\ud800","value":1}""", "(no path)", "1")]
    [Arguments("""{"path":"a","value":{"b":1,"\ud800":2}}""", "a", "{b, ?}")]
    [Arguments("""{"path":"a","value":1,"\ud800":0}""", "a", "1")]
    public async Task A_Value_Is_Told_In_One_Line(string value, string path, string summary)
    {
        var row = RawDelta.Parse($$"""{"updates":[{"values":[{{value}}]}]}""", Now).Single();

        await Assert.That((row.Path, row.ValueSummary)).IsEqualTo((path, summary));
    }

    [Test]
    [Arguments("navigation.speedOverGround", "navigation.speedOverGround", true)]
    [Arguments("navigation.speedOverGround", "navigation.position", false)]
    [Arguments("notifications.*", "notifications.mob", true)]
    [Arguments("notifications.*", "navigation.position", false)]
    [Arguments("radars.*.controls.power", "radars.nav1.controls.power", true)]
    [Arguments("radars.*.controls.power", "radars.nav1.controls.range", false)]
    [Arguments("radars.*.controls.power", "x.controls.power.radars.nav1", false)]
    [Arguments("radars.*.x", ".x radars.", false)]
    public async Task A_Message_Is_Found_By_The_Path_It_Was_Subscribed_With(string subscribed, string path, bool isFound)
    {
        string json = $$"""{"context":"vessels.self","updates":[{"values":[{"path":"{{path}}","value":1}]}]}""";

        await Assert.That(RawDelta.Mentions(json, subscribed)).IsEqualTo(isFound);
    }

    [Test]
    [Arguments("""{"source":"old.style"}""", "old.style", "style")]
    [Arguments("""{"source":{"label":"n2k","pgn":129025}}""", "n2k", "n2k")]
    [Arguments("""{"source":{"pgn":129025}}""", "", "")]
    [Arguments("""{"$source":"odd."}""", "odd.", "odd.")]
    public async Task The_Source_Is_Read_In_Each_Form(string update, string source, string label)
    {
        var row = RawDelta.Parse($$"""{"updates":[{{update}}]}""", Now).Single();

        await Assert.That((row.Source, row.SourceLabel)).IsEqualTo((source, label));
    }

    [Test]
    public async Task A_Broken_Text_Of_An_Update_Costs_Only_Itself()
    {
        var row = RawDelta.Parse("""
            {"context":"\ud800","updates":[{"$source":"\ud800","timestamp":"\ud800","values":[{"path":"a","value":1}]}]}
            """, Now).Single();

        await Assert.That((row.TimeLabel, row.ContextLabel, row.SourceLabel, row.Path))
            .IsEqualTo((Clock(Now), "--", "", "a"));
    }
}
