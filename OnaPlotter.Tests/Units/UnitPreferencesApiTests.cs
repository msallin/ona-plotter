using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Units;

/// <summary><see cref="UnitPreferencesApi"/>: which preset the server gives
/// this device, asked for with GETs only.</summary>
public class UnitPreferencesApiTests
{
    private const string UserFile = "/signalk/v1/applicationData/user/unitpreferences/1.0.0";
    private const string Active = "/signalk/v1/unitpreferences/active";
    private const string Presets = "/signalk/v1/unitpreferences/presets/";

    // As a 2.38 server answers, shortened: a unit without a conversion has no formula.
    private const string NauticalMetric = """
        { "version": "1.0.0", "name": "Nautical (Metric)", "categories": {
          "speed": { "baseUnit": "m/s", "targetUnit": "kn", "displayFormat": "0.0", "formula": "value * 1.94384", "symbol": "kn" },
          "depth": { "baseUnit": "m", "targetUnit": "m", "displayFormat": "0.0" },
          "length": { "baseUnit": "m", "targetUnit": "m", "displayFormat": "0.0" },
          "distance": { "baseUnit": "m", "targetUnit": "naut-mile", "symbol": "nmi" },
          "pressure": { "baseUnit": "Pa", "targetUnit": "mbar", "symbol": "mbar" } } }
        """;
    private const string ImperialUs = """
        { "name": "Imperial (US)", "categories": {
          "speed": { "targetUnit": "mph" }, "depth": { "targetUnit": "foot" }, "length": { "targetUnit": "foot" },
          "distance": { "targetUnit": "mile" }, "pressure": { "targetUnit": "psi" } } }
        """;

    private sealed class Server
    {
        public Dictionary<string, (HttpStatusCode Status, string Body)> Answers { get; } = [];
        public List<string> Asked { get; } = [];

        public UnitPreferencesApi Api() => new(ApiTestHelpers.MockClient(req =>
        {
            Asked.Add($"{req.Method} {req.RequestUri!.AbsolutePath}");
            if (!Answers.TryGetValue(req.RequestUri.AbsolutePath, out var a)) return new(HttpStatusCode.NotFound);
            if (a.Status == 0) throw new HttpRequestException("no route to host");
            return new(a.Status) { Content = new StringContent(a.Body) };
        }), ApiTestHelpers.FixedBaseUrl(), NullLogger<UnitPreferencesApi>.Instance);
    }

    [Test]
    [Arguments(HttpStatusCode.OK, "{}")] // nobody signed in
    [Arguments(HttpStatusCode.Unauthorized, "")]
    [Arguments(HttpStatusCode.NotFound, "")] // a server without security
    public async Task WithoutAChoiceOfTheUsers_ThePresetForEverybody(HttpStatusCode userStatus, string userFile)
    {
        var server = new Server { Answers = { [UserFile] = (userStatus, userFile), [Active] = (HttpStatusCode.OK, NauticalMetric) } };

        var result = await server.Api().GetAsync();

        await Assert.That(result.Value).IsEqualTo(new ServerUnits(UnitSystem.NauticalMetric, "Nautical (Metric)", ForUser: false, ""));
        await Assert.That(server.Asked).IsEquivalentTo([$"GET {UserFile}", $"GET {Active}"]);
    }

    [Test]
    public async Task TheUsersOwnPreset_GoesFirst_AndWhatOnaCannotShowIsNamed()
    {
        var server = new Server
        {
            Answers =
            {
                [UserFile] = (HttpStatusCode.OK, """{ "activePreset": "imperial-us", "primaryCategories": {} }"""),
                [Presets + "imperial-us"] = (HttpStatusCode.OK, ImperialUs),
                [Active] = (HttpStatusCode.OK, NauticalMetric),
            },
        };

        var result = await server.Api().GetAsync();

        await Assert.That(result.Value).IsEqualTo(new ServerUnits(
            UnitSystem.ImperialUs with { Pressure = Unit.Hectopascals }, "Imperial (US)", ForUser: true, "psi for pressure"));
        await Assert.That(server.Asked).IsEquivalentTo([$"GET {UserFile}", $"GET {Presets}imperial-us"]);
    }

    [Test]
    public async Task AUsersPresetThatIsGone_FallsBackToEverybodys()
    {
        var server = new Server
        {
            Answers =
            {
                [UserFile] = (HttpStatusCode.OK, """{ "activePreset": "my boat/2" }"""),
                [Active] = (HttpStatusCode.OK, ImperialUs),
            },
        };

        var result = await server.Api().GetAsync();

        await Assert.That(result.Value!.ForUser).IsFalse();
        await Assert.That(result.Value.Units.Depth).IsEqualTo(Unit.Feet);
        await Assert.That(server.Asked[1]).IsEqualTo($"GET {Presets}my%20boat%2F2");
    }

    [Test]
    public async Task AServerWithoutUnitPreferences_IsAnAnswerToo()
    {
        var result = await new Server().Api().GetAsync();

        await Assert.That(result.Success).IsTrue();
        await Assert.That(result.Value).IsNull();
    }

    // Any of the requests may break on a weak link. Everybody's units are then
    // no stand-in for the user's own, and none says that there are none.
    [Test]
    [Arguments(UserFile, HttpStatusCode.InternalServerError)]
    [Arguments(UserFile, (HttpStatusCode)0)]
    [Arguments(Presets + "imperial-us", HttpStatusCode.BadGateway)]
    [Arguments(Presets + "imperial-us", (HttpStatusCode)0)]
    [Arguments(Active, HttpStatusCode.InternalServerError)]
    [Arguments(Active, (HttpStatusCode)0)]
    [Arguments(Active, HttpStatusCode.Unauthorized)]
    public async Task ABrokenRequest_IsAFailure(string path, HttpStatusCode status)
    {
        var server = new Server { Answers = { [Active] = (HttpStatusCode.OK, NauticalMetric) } };
        if (path != Active)
        {
            server.Answers[UserFile] = (HttpStatusCode.OK, """{ "activePreset": "imperial-us" }""");
            server.Answers[Presets + "imperial-us"] = (HttpStatusCode.OK, ImperialUs);
        }
        server.Answers[path] = (status, "");

        await Assert.That((await server.Api().GetAsync()).Success).IsFalse();
    }

    [Test]
    [Arguments("[]")]
    [Arguments("{}")]
    [Arguments("""{ "categories": 3 }""")]
    [Arguments("<html>an app that answers every address</html>")]
    public async Task WhatIsNoPreset_IsAFailure(string body)
    {
        var server = new Server { Answers = { [Active] = (HttpStatusCode.OK, body) } };

        await Assert.That((await server.Api().GetAsync()).Success).IsFalse();
    }

    [Test]
    public async Task OddCategories_GetOnasOwnUnits()
    {
        var server = new Server
        {
            Answers =
            {
                [Active] = (HttpStatusCode.OK, """{ "categories": { "depth": "foot", "speed": { "targetUnit": 5 }, "length": { "targetUnit": "foot" }, "distance": { "targetUnit": "furlong" }, "pressure": { "targetUnit": "psi" } } }"""),
            },
        };

        var result = await server.Api().GetAsync();

        await Assert.That(result.Value).IsEqualTo(new ServerUnits(UnitSystem.NauticalMetric with { Length = Unit.Feet },
            "unnamed", ForUser: false, "furlong for distance, psi for pressure"));
    }

    [Test]
    public async Task ACategoryThePresetLeavesOut_KeepsOnasUnit()
    {
        var server = new Server { Answers = { [Active] = (HttpStatusCode.OK, """{ "name": "Bare", "categories": {} }""") } };

        var result = await server.Api().GetAsync();

        await Assert.That(result.Value).IsEqualTo(new ServerUnits(UnitSystem.NauticalMetric, "Bare", ForUser: false, ""));
    }
}
