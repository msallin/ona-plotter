using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Settings;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary><see cref="UnitsCard"/>: the choice, and what the server
/// said.</summary>
public class UnitsCardTests
{
    private static (IRenderedComponent<UnitsCard> Card, FakeSettings Settings, FakeUnitPreferences Units) Render(BunitContext ctx,
        ServerUnitsState state = ServerUnitsState.Offered, ServerUnits? server = null)
    {
        var settings = new FakeSettings();
        var units = new FakeUnitPreferences(server?.Units) { State = state, Server = server };
        ctx.Services.AddSingleton<IAppSettings>(settings);
        ctx.Services.AddSingleton<IUnitPreferences>(units);
        return (ctx.Render<UnitsCard>(), settings, units);
    }

    private static string ServerLine(IRenderedComponent<UnitsCard> card) =>
        System.Text.RegularExpressions.Regex.Replace(card.Find(".units-server").TextContent, @"\s+", " ").Trim();

    public static IEnumerable<Func<(ServerUnitsState, ServerUnits?, string)>> Answers()
    {
        var feet = new ServerUnits(UnitSystem.NauticalImperialUs, "Nautical Imperial (US)", false, "");
        yield return () => (ServerUnitsState.Offered, feet, "Nautical Imperial (US), for everybody. Shown: kn, nm, ft, inHg");
        yield return () => (ServerUnitsState.Offered, feet with { ForUser = true, Unknown = "psi for pressure" },
            "Nautical Imperial (US), your own choice. Ona has no psi for pressure. Shown: kn, nm, ft, inHg");
        yield return () => (ServerUnitsState.Failed, feet,
            "The server does not answer. It told last: Nautical Imperial (US), for everybody. Shown: kn, nm, ft, inHg");
        yield return () => (ServerUnitsState.Failed, null, "The server did not tell its units. Shown for now: kn, nm, m, hPa");
        yield return () => (ServerUnitsState.NotOffered, null, "This server has no unit preference. Shown: kn, nm, m, hPa");
        yield return () => (ServerUnitsState.Unknown, null, "Waiting for the server. Shown for now: kn, nm, m, hPa");
    }

    [Test]
    [MethodDataSource(nameof(Answers))]
    public async Task FollowingTheServer_SaysWhatItAskedFor_AndWhatIsShown(ServerUnitsState state, ServerUnits? server, string line)
    {
        await using var ctx = new BunitContext();
        var (card, _, _) = Render(ctx, state, server);
        await Assert.That(card.Find("select").GetAttribute("value")).IsEqualTo("server");
        await Assert.That(ServerLine(card)).IsEqualTo(line);
    }

    [Test]
    public async Task ASetOfItsOwn_IsKept_AndTheServersLineGoes()
    {
        await using var ctx = new BunitContext();
        var (card, settings, _) = Render(ctx);
        await Assert.That(card.FindAll("option").Select(o => o.TextContent)).Contains("Metric - km/h, km, m, hPa");

        await card.Find("select").ChangeAsync(new() { Value = "imperial-uk" });

        await Assert.That(settings.Units).IsEqualTo(UnitChoice.ImperialUk);
        await Assert.That(card.FindAll(".units-server")).IsEmpty();
        await Assert.That(card.FindAll("button:not(.setting-more)")).IsEmpty();
    }

    [Test]
    public async Task TheServerIsAskedAgain_OnRequest()
    {
        await using var ctx = new BunitContext();
        var (card, _, units) = Render(ctx, ServerUnitsState.NotOffered);
        units.Server = new ServerUnits(UnitSystem.Metric, "Metric System", false, "");
        units.State = ServerUnitsState.Offered;

        await card.Find(".units-server ~ button").ClickAsync(new());

        await Assert.That(units.Refreshes).IsEqualTo(1);
        await Assert.That(ServerLine(card)).StartsWith("Metric System, for everybody.");
    }

    [Test]
    public async Task WhileTheServerIsAsked_ItCannotBeAskedAgain()
    {
        await using var ctx = new BunitContext();
        var units = new SlowServer();
        ctx.Services.AddSingleton<IAppSettings>(new FakeSettings());
        ctx.Services.AddSingleton<IUnitPreferences>(units);
        var card = ctx.Render<UnitsCard>();

        var asking = card.Find(".units-server ~ button").ClickAsync(new());
        await Assert.That(card.Find(".units-server ~ button").TextContent).IsEqualTo("Asking...");
        await Assert.That(card.Find(".units-server ~ button").HasAttribute("disabled")).IsTrue();

        units.Answer.SetResult();
        await asking;
        await Assert.That(card.Find(".units-server ~ button").HasAttribute("disabled")).IsFalse();
    }

    private sealed class SlowServer : IUnitPreferences
    {
        public TaskCompletionSource Answer { get; } = new();
        public UnitSystem Current => UnitSystem.NauticalMetric;
        public ServerUnits? Server => null;
        public ServerUnitsState State => ServerUnitsState.Unknown;
        public event Action? Changed { add { } remove { } }
        public Task RefreshAsync() => Answer.Task;
    }
}
