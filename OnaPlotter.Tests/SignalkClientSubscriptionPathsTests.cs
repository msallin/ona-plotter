using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests;

/// <summary>What the client subscribes to on every connect.</summary>
[TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
public class SignalkClientSubscriptionPathsTests
{
    private static SignalkClient NewClient(FakeStreamSocket? socket = null) => TestSignalkClient.New(
        http: ApiTestHelpers.MockClient(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
        connect: (_, _) => Task.FromResult<WebSocket>(socket ?? new FakeStreamSocket()));

    [Test]
    public async Task A_Connect_Asks_For_Every_Tier_In_Order_With_Rows_The_Server_Understands()
    {
        // signalk-server answers a period without the policy "fixed", and
        // any policy but "fixed" and "instant", with an error text for every
        // path it knows.
        var socket = new FakeStreamSocket();
        await using var client = NewClient(socket);

        await client.StartAsync();

        var expected = SignalkSubscriptions.Tiers.Select(t =>
            $$"""{"context":"{{t.Context}}","subscribe":[{{string.Join(',', t.Paths.Select(p => $$"""{"path":"{{p}}","policy":"instant"}"""))}}]}""");
        await Assert.That(string.Join('\n', socket.Sent.Select(Normalized))).IsEqualTo(string.Join('\n', expected));

        static string Normalized(string message)
        {
            using var doc = JsonDocument.Parse(message);
            var rows = doc.RootElement.GetProperty("subscribe").EnumerateArray().Select(row =>
                "{" + string.Join(',', row.EnumerateObject().OrderBy(m => m.Name, StringComparer.Ordinal).Select(m => $"\"{m.Name}\":{m.Value.GetRawText()}")) + "}");
            return $$"""{"context":"{{doc.RootElement.GetProperty("context")}}","subscribe":[{{string.Join(',', rows)}}]}""";
        }
    }

    [Test]
    public async Task Every_Path_The_Boat_Reads_Is_Subscribed()
    {
        // The wildcard of the notifications covers those with a handler.
        bool IsSubscribed(string path) => SignalkSubscriptions.OwnBoatPaths.Contains(path)
            || path.StartsWith("notifications.", StringComparison.Ordinal);
        var read = SelfDeltaHandler.ShapedPaths.Where(p => p != "")
            .Concat(Enum.GetValues<InstrumentChannel>().Select(InstrumentFreshnessTests.PathOf));

        await Assert.That(read.Where(p => !IsSubscribed(p))).IsEmpty();
    }

    // What a path may carry. Only one of them means anything on most.
    private static readonly string[] Shapes =
        ["1", "true", "\"2026-05-01T10:00:00Z\"", """{"href":"/resources/routes/a","latitude":1,"longitude":2}"""];

    private static void Tell(SignalkClient client, string path)
    {
        foreach (string shape in Shapes)
            client.ProcessMessage($$"""{"context":"vessels.self","updates":[{"values":[{"path":"{{path}}","value":{{shape}}}]}]}""");
    }

    [Test]
    public async Task Every_Path_Subscribed_For_Own_Boat_Is_Read()
    {
        var unread = new List<string>();
        foreach (string path in SignalkSubscriptions.SelfPaths.Where(p => !p.Contains('*')))
        {
            await using var client = NewClient();
            bool isRead = false;
            client.OnDataChanged += () => isRead = true;
            Tell(client, path);
            if (!isRead) unread.Add(path);
        }

        await Assert.That(unread).IsEmpty();
    }

    [Test]
    public async Task The_Subscribed_Paths_Bring_All_The_Boat_Shows()
    {
        // The instruments are in Every_Path_The_Boat_Reads_Is_Subscribed.
        await using var client = NewClient();
        foreach (string path in SignalkSubscriptions.OwnBoatPaths) Tell(client, path);

        var d = client.Data;
        (string What, object? Value)[] shown =
        [
            ("name", client.OwnIdentity.Name), ("MMSI", client.OwnIdentity.Mmsi), ("call sign", client.OwnIdentity.CallSign),
            ("route", d.ActiveRouteHref), ("route name", d.ActiveRouteName), ("route direction", d.ActiveRouteReverse),
            ("waypoint number", d.ActiveRoutePointIndex), ("waypoints", d.ActiveRoutePointTotal),
            ("next point", d.CourseNextPointLatitude), ("start of the leg", d.CoursePreviousPointLatitude),
            ("distance", d.CourseNextPointDistance), ("bearing", d.CourseNextPointBearing),
            ("time to go", d.CourseNextPointTimeToGo), ("VMG", d.CourseNextPointVmg), ("cross-track error", d.CrossTrackError),
            ("distance of the route", d.ActiveRouteDistanceRemaining), ("time of the route", d.ActiveRouteTimeToGo),
            ("arrival circle", d.CourseArrivalCircleMeters), ("auto advance", d.ServerAutoAdvance),
            ("passed", d.PerpendicularPassed), ("arrived", d.ArrivalCircleEntered),
            ("anchor", d.AnchorLatitude), ("anchor radius", d.AnchorMaxRadius),
            ("tide", d.TideHeightNow), ("high water", d.TideHeightHigh), ("low water", d.TideHeightLow),
            ("time of high water", d.TideTimeHigh), ("time of low water", d.TideTimeLow),
            ("tide station", d.TideStationName), ("distance of the tide station", d.TideStationDistance),
            ("sun", d.SunState), ("draft", d.DraftFromSignalK), ("variation", d.MagneticVariation),
            ("collision alerts pause", d.CollisionAlertsPaused), ("collision alerts status", d.CollisionAlertsStatus),
        ];
        await Assert.That(shown.Where(s => s.Value is null).Select(s => s.What)).IsEmpty();
    }

    [Test]
    public async Task Changes_Of_Every_Resource_Shown_And_All_Of_Every_Mark_Are_Asked_For()
    {
        IReadOnlyList<string> PathsOf(string c) => SignalkSubscriptions.Tiers.Single(t => t.Context == c).Paths;

        await Assert.That(PathsOf("*")).IsEquivalentTo(
            ["resources.routes.*", "resources.waypoints.*", "resources.notes.*", "resources.regions.*",
             "resources.charts.*"]);
        await Assert.That(PathsOf("atons.*")).IsEquivalentTo(["*"]);
    }

    [Test]
    public async Task Each_Path_Lives_In_Exactly_One_Tier()
    {
        // Subscribing the same path under two tiers of the same kind of
        // context (vessels.self is one of vessels.*) means the server
        // delivers it twice.
        var twice = SignalkSubscriptions.Tiers
            .SelectMany(t => t.Paths.Select(p => (Context: t.Context.Split('.')[0], Path: p)))
            .GroupBy(x => x)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key.Path);

        await Assert.That(twice).IsEmpty();
    }

    [Test]
    [Arguments("vessels.*", "sar.*")]
    [Arguments("atons.*", "shore.basestations.*")]
    public async Task Both_Kinds_Of_A_Target_Bring_The_Same_Paths(string context, string other)
    {
        // Distress beacons are tracked as vessels, base stations as AtoNs.
        IReadOnlyList<string> PathsOf(string c) => SignalkSubscriptions.Tiers.Single(t => t.Context == c).Paths;

        await Assert.That(PathsOf(other)).IsEquivalentTo(PathsOf(context));
    }

    [Test]
    public async Task RadarControls_Tier_Subscribes_The_Controls_The_Overlay_Reads()
    {
        // mayara publishes many more; the plotter reads no other one live.
        var tier = SignalkSubscriptions.Tiers.Single(t => t.Paths.Contains("radars.*.controls.range"));

        await Assert.That(tier.Context).IsEqualTo("vessels.self");
        await Assert.That(tier.Paths).IsEquivalentTo(new[]
        {
            "radars.*.controls.power", "radars.*.controls.range",
            "radars.*.controls.antennaForward", "radars.*.controls.antennaStarboard",
        });
    }

    [Test]
    public async Task Every_Server_Notification_Of_Own_Boat_Is_Subscribed()
    {
        // Without it an alarm the server decides on is silent here.
        await Assert.That(SignalkSubscriptions.SelfPaths).Contains("notifications.*");
    }
}
