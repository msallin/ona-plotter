using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

public class NoteApiTests
{
    private static NoteApi Api(HttpClient http) =>
        new(http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<NoteApi>.Instance);

    [Test]
    public async Task Create_EmitsBarePositionObject()
    {
        // Pins the SignalK Note resource contract. Unlike routes and
        // waypoints, notes use a bare {title, description, position:
        // {latitude, longitude}} shape with NO Feature wrapper. This
        // is the panaaj/sk-types spec; adding a Feature object would
        // make notes disappear in peer SignalK clients.
        string? capturedBody = null;
        string? capturedUrl = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedUrl = req.RequestUri?.AbsoluteUri;
            capturedBody = req.Content?.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{ "state": "COMPLETED", "statusCode": 200, "id": "n-42" }""")
            };
        });
        var api = Api(http);

        var r = await api.CreateAsync(new("n-42", "Kelp patch", "Watch the prop here", 47.4, 8.5));

        await Assert.That(r.Success).IsTrue();
        await Assert.That((r.Value!.Id, r.Value.Title, r.Value.Position!.Longitude)).IsEqualTo(("n-42", "Kelp patch", 8.5));
        await Assert.That(capturedUrl).EndsWith("/resources/notes/n-42");
        await Assert.That(capturedBody).IsNotNull();
        await Assert.That(capturedBody).Contains("\"title\":\"Kelp patch\"");
        await Assert.That(capturedBody).Contains("\"description\":\"Watch the prop here\"");
        await Assert.That(capturedBody).Contains("\"position\"");
        await Assert.That(capturedBody).Contains("\"latitude\":47.4");
        await Assert.That(capturedBody).Contains("\"longitude\":8.5");
        // Guard against accidentally re-introducing the Feature wrapper.
        await Assert.That(capturedBody!.Contains("\"feature\"")).IsFalse();
        await Assert.That(capturedBody.Contains("\"geometry\"")).IsFalse();
    }

    // The server gets exactly this: the keys in this order, and text outside
    // plain ASCII escaped.
    [Test]
    [Arguments("", "\"\"")]
    [Arguments("ä ' + <", "\"\\u00E4 \\u0027 \\u002B \\u003C\"")]
    public async Task Create_SendsExactlyThisBody(string description, string written)
    {
        (string? Type, string Body) sent = default;
        var http = ApiTestHelpers.MockClient(req =>
        {
            sent = (req.Content!.Headers.ContentType?.ToString(), req.Content.ReadAsStringAsync().Result);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var api = Api(http);

        await api.CreateAsync(new("n1", "Kelp", description, 47.4, 8.5));

        var createdAt = OnaPlotter.Utilities.SignalkTimestamp.FormatUtc(TestClock.FixedUtcNow);
        await Assert.That(sent.Body).IsEqualTo(
            $$$"""{"title":"Kelp","description":{{{written}}},"position":{"latitude":47.4,"longitude":8.5},"createdAt":"{{{createdAt}}}"}""");
        await Assert.That(sent.Type).IsEqualTo("application/json; charset=utf-8");
    }

    [Test]
    public async Task GetAll_ParsesPositionAndKeyAsId()
    {
        var body = """
        {
            "abc-1": { "title": "Kelp", "description": "seaweed here",
                       "position": { "latitude": 47.4, "longitude": 8.5 } },
            "abc-2": { "title": "No position" },
            "abc-3": { "title": "Off the globe", "position": { "latitude": 147.4, "longitude": 8.5 } },
            "abc-4": { "title": "Half a position", "position": { "latitude": 47.4 } }
        }
        """;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var api = Api(http);

        var notes = await api.GetAllAsync();

        // Notes without a renderable position are dropped so the map
        // layer doesn't have to special-case them.
        await Assert.That(notes.Count).IsEqualTo(1);
        await Assert.That(notes[0].Id).IsEqualTo("abc-1");
        await Assert.That(notes[0].Title).IsEqualTo("Kelp");
        await Assert.That(notes[0].Description).IsEqualTo("seaweed here");
        var pos = notes[0].Position;
        await Assert.That(pos).IsNotNull();
        await Assert.That(pos!.Latitude).IsEqualTo(47.4);
        await Assert.That(pos.Longitude).IsEqualTo(8.5);
    }

    [Test]
    public async Task Delete_UrlEncodesId()
    {
        string? capturedUrl = null;
        HttpMethod? capturedMethod = null;
        var http = ApiTestHelpers.MockClient(req =>
        {
            capturedMethod = req.Method;
            capturedUrl = req.RequestUri?.AbsoluteUri;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var api = Api(http);

        var r = await api.DeleteAsync("id with space");

        await Assert.That(r.Success).IsTrue();
        await Assert.That(capturedMethod).IsEqualTo(HttpMethod.Delete);
        await Assert.That(capturedUrl).EndsWith("/notes/id%20with%20space");
    }

    [Test]
    public async Task ANoteTheServerAnswersWithNull_IsUnreadable()
    {
        var api = Api(ApiTestHelpers.JsonClient(_ => "null"));

        await Assert.That((await api.GetAsync("n1")).IsUnreadable).IsTrue();
    }

    // Its place would be what the list shows it by.
    [Test]
    public async Task ANoteWithoutAPosition_IsNotWritten()
    {
        int requests = 0;
        var api = Api(ApiTestHelpers.JsonClient(_ => { requests++; return "{}"; }));

        var saved = await api.UpdateAsync(new() { Id = "n1", Title = "Old" }, "New", null);

        await Assert.That((saved.Outcome, requests)).IsEqualTo((WriteOutcome.Refused, 0));
    }

    [Test]
    public async Task ANoteOffTheChart_IsNotWritten_AndTheHelmIsToldWhy()
    {
        int requests = 0;
        var api = Api(ApiTestHelpers.JsonClient(_ => { requests++; return "{}"; }));

        var saved = await api.CreateAsync(new("n1", "Fuel", "", 91, 8));

        await Assert.That((saved.Outcome, saved.Error, requests))
            .IsEqualTo((WriteOutcome.Refused, "its position is not on the chart", 0));
    }
}
