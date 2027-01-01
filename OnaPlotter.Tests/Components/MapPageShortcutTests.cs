using System.Net;
using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Engine;

namespace OnaPlotter.Tests.Components;

/// <summary>What the keys do on the Map page. Which key stands for which
/// shortcut is in MapKeyboardShortcutsTests, Escape in MapPageEscapeTests, the
/// M key in MapPageMobTests, undo in MapPageEditTests and
/// MapPageEscapeTests.</summary>
public class MapPageShortcutTests
{
    private static Task PressAsync(MapPageFixture page, string key) =>
        page.Cut.InvokeAsync(() => page.Cut.Instance.OnKeyShortcut(key));

    private static bool IsLit(MapPageFixture page, string button) =>
        page.Cut.Find($".map-controls button[title^='{button}']").ClassList.Contains("active");

    [Test]
    public async Task F_Follows_The_Boat_And_Lets_Go_Of_It()
    {
        await using var page = new MapPageFixture();
        page.Settings.FollowBoat = false;
        await page.RenderAsync();

        await PressAsync(page, "f");
        await Assert.That((page.Settings.FollowBoat, (bool)page.LastCall("SetFollow")![0]!, IsLit(page, "Follow boat"))).IsEqualTo((true, true, true));

        await PressAsync(page, "f");
        await Assert.That((page.Settings.FollowBoat, (bool)page.LastCall("SetFollow")![0]!, IsLit(page, "Follow boat"))).IsEqualTo((false, false, false));
    }

    [Test]
    public async Task O_Turns_The_Chart_From_North_To_Course_Head_And_Waypoint_Up_And_Back()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        string Label() => page.Cut.FindComponent<MapControls>().Instance.OrientationLabel;
        await Assert.That(Label()).IsEqualTo("N\u2191");

        foreach (var (turned, label) in new[]
            { (OrientationMode.Course, "C\u2191"), (OrientationMode.Head, "H\u2191"),
              (OrientationMode.Waypoint, "W\u2191"), (OrientationMode.North, "N\u2191") })
        {
            await PressAsync(page, "o");
            await Assert.That((OrientationMode)page.LastCall("SetMapOrientation")![0]!).IsEqualTo(turned);
            await Assert.That(Label()).IsEqualTo(label);
        }
    }

    [Test]
    public async Task N_Switches_The_Night_Colours_Of_The_Chart_And_The_Buttons()
    {
        await using var page = await new MapPageFixture().RenderAsync();

        await PressAsync(page, "n");

        await Assert.That((page.Settings.NightMode, (bool)page.LastCall("SetNightMode")![0]!)).IsEqualTo((true, true));
        await Assert.That(page.Cut.FindComponent<MapControls>().Instance.NightMode).IsTrue();
    }

    [Test]
    public async Task L_Switches_The_Laylines_And_R_Starts_And_Ends_The_Race_Timer()
    {
        await using var page = new MapPageFixture();
        page.Settings.SailingMode = "race";
        await page.RenderAsync();
        bool laylines = page.Settings.LaylinesVisible;

        await PressAsync(page, "l");
        await Assert.That(page.Settings.LaylinesVisible).IsEqualTo(!laylines);

        await PressAsync(page, "r");
        await Assert.That(IsLit(page, "Race timer")).IsTrue();
        await PressAsync(page, "r");
        await Assert.That(IsLit(page, "Race timer")).IsFalse();
    }

    // What it shows is in MapPageShipTrackTests.
    [Test]
    public async Task T_Fits_The_Track()
    {
        await using var page = await new MapPageFixture().RenderAsync();

        await PressAsync(page, "t");

        await Assert.That(page.Calls.GetValueOrDefault("ZoomToBoat")).IsEqualTo(1);
    }

    [Test]
    [Arguments("+", true)]
    [Arguments("-", false)]
    public async Task Plus_And_Minus_Zoom_One_Step(string key, bool zoomsIn)
    {
        await using var page = await new MapPageFixture().RenderAsync();

        await PressAsync(page, key);

        await Assert.That((bool)page.LastCall("ZoomByStep")![0]!).IsEqualTo(zoomsIn);
    }

    // A brush of a key on a touch helm's keyboard opens no card.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_Question_Mark_Opens_And_Closes_The_Help_Where_Hints_Are_On(bool hints)
    {
        await using var page = new MapPageFixture();
        page.Settings.ShowKeyboardHints = hints;
        await page.RenderAsync();
        int Cards() => page.Cut.FindComponents<MapShortcutsOverlay>().Count;

        await PressAsync(page, "?");
        await Assert.That(Cards()).IsEqualTo(hints ? 1 : 0);
        await PressAsync(page, "?");
        await Assert.That(Cards()).IsEqualTo(0);
    }

    [Test]
    public async Task A_Key_That_Stands_For_Nothing_Does_Nothing()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        int calls = page.Log.Count;

        await PressAsync(page, "x");

        await Assert.That(page.Log.Count).IsEqualTo(calls);
        await Assert.That(page.Told).IsEmpty();
    }

    [Test]
    public async Task A_Raises_The_Anchor_On_The_Second_Press_And_Sends_No_Other_While_That_One_Is_Out()
    {
        List<string> sent = [];
        var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var page = new MapPageFixture
        {
            Answer = request =>
            {
                if (request.Method == HttpMethod.Get) return null;
                sent.Add(request.RequestUri!.AbsolutePath);
                return answer.Task;
            },
        };
        await page.RenderAsync();
        await page.ReceiveAsync("vessels.self",
            ("navigation.position", """{"latitude":47,"longitude":8}"""),
            ("navigation.anchor.position", """{"latitude":47.0001,"longitude":8}"""),
            ("navigation.anchor.maxRadius", "50"));
        await page.Until(() => page.Cut.Find(".map-container").GetAttribute("data-anchor-state") == "holding");

        await PressAsync(page, "a");
        await Assert.That(page.Told).IsEquivalentTo(["Press A again to raise the anchor"]);
        await Assert.That(sent).IsEmpty();

        var raising = PressAsync(page, "a");
        await page.Until(() => sent.Count == 1);
        await Assert.That(sent[0]).EndsWith("/navigation/anchor/position");
        await PressAsync(page, "a");
        await PressAsync(page, "a");
        await Assert.That(sent).Count().IsEqualTo(1);
        await Assert.That(page.Told).Count().IsEqualTo(1);

        answer.SetResult(new(HttpStatusCode.OK) { Content = new StringContent("""{"state":"COMPLETED","statusCode":200}""") });
        await raising;
    }
}
