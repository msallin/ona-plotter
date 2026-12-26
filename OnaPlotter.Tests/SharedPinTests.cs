using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class SharedPinTests
{
    private const string Feature =
        """{"type":"Feature","geometry":{"type":"Point","coordinates":[-77.0,26.6]},"properties":{"name":"Good holding"}}""";

    [Test]
    public async Task A_Shared_Mob_Is_Read_Back_As_Its_Name_Description_And_Exact_Position()
    {
        var mob = new SignalkWaypoint { Name = "MOB 12:58:30", Description = "Red jacket\nport side", IsMob = true, IsMobActive = true };

        string text = SharedPin.Text(mob, 26.6412345678, -77.0123456789);

        await Assert.That(text).DoesNotContain("isMob");
        await Assert.That(SharedPin.TryRead(text, out var pin)).IsTrue();
        await Assert.That(pin).IsEqualTo(new SharedPin("MOB 12:58:30", "Red jacket\nport side", 26.6412345678, -77.0123456789));
    }

    [Test]
    public async Task A_Shared_Notes_Title_Is_The_Name()
    {
        var note = new SignalkNote { Title = "Fuel dock", Description = "VHF 16" };

        await Assert.That(SharedPin.TryRead(SharedPin.Text(note, 26.5, -77.1), out var pin)).IsTrue();
        await Assert.That(pin).IsEqualTo(new SharedPin("Fuel dock", "VHF 16", 26.5, -77.1));
    }

    [Test]
    [Arguments("[12:04] Anna: " + Feature + " see you there")]
    [Arguments("Good holding\r\n" + Feature + "\r\n")]
    [Arguments(":{ " + Feature + " }:")]
    [Arguments("{smile} {\"a\":1} " + Feature + " {")]
    public async Task What_A_Messenger_Puts_Around_It_Is_Passed_Over(string text)
    {
        await Assert.That(SharedPin.TryRead(text, out var pin)).IsTrue();
        await Assert.That(pin).IsEqualTo(new SharedPin("Good holding", null, 26.6, -77.0));
    }

    [Test]
    [Arguments("47.6375, -3.5")]
    [Arguments("} {")]
    [Arguments("{")]
    [Arguments("""{"type":"Feature"}""")]
    [Arguments("""[{"type":"Feature"}]""")]
    [Arguments("""{"type":"FeatureCollection","features":[]}""")]
    [Arguments("""{"type":"Feature","geometry":{"type":"LineString","coordinates":[[1,2],[3,4]]}}""")]
    [Arguments("""{"type":"Feature","geometry":{"type":"Point","coordinates":[10,91]}}""")]
    [Arguments("""{"type":"Feature","geometry":{"type":"Point","coordinates":[1e999,1]}}""")]
    [Arguments("""{"type":"Feature","geometry":{"type":"Point","coordinates":["8","47"]}}""")]
    [Arguments("""{"type":"Feature","geometry":{"type":"Point","coordinates":[8]}}""")]
    [Arguments(Feature + " and " + Feature)]
    [Arguments("{ " + Feature + " } and " + Feature)]
    [Arguments("""{"type":"Feature","geometry":{"type":"Point","coordinates":[360.001,47]}}""")]
    [Arguments("""{"type":"Feature","geometry":{"type":"Point","coordinates":[-750,47]}}""")]
    [Arguments("""{"type":"Feature","geometry":{"type":"Point","coordinates":[1e300,47]}}""")]
    public async Task Anything_But_One_Point_With_A_Position_Is_Refused(string text) =>
        await Assert.That(SharedPin.TryRead(text, out _)).IsFalse();

    [Test]
    [Arguments(180, 180)]
    [Arguments(-180, -180)]
    [Arguments(190, -170)]
    [Arguments(-190, 170)]
    [Arguments(360, 0)]
    [Arguments(-360, 0)]
    public async Task A_Longitude_Across_The_Antimeridian_Is_Taken_Back_Within_Half_A_Turn(double sent, double read)
    {
        string text = SharedPin.Text(new SignalkWaypoint(), 47, sent);

        await Assert.That(SharedPin.TryRead(text, out var pin)).IsTrue();
        await Assert.That(pin!.Lon).IsEqualTo(read).Within(1e-9);
    }

    [Test]
    public async Task A_Name_Is_One_Line_Of_Limited_Length()
    {
        string text = SharedPin.Text(new SignalkWaypoint { Name = "Bad\r\nplace\u0007\u202e  " + new string('x', 200) }, 47, 8);

        await Assert.That(SharedPin.TryRead(text, out var pin)).IsTrue();
        await Assert.That(pin!.Name).IsEqualTo("Bad place " + new string('x', 90));
    }

    [Test]
    public async Task A_Text_With_More_Braces_Than_Are_Tried_Is_Refused()
    {
        await Assert.That(SharedPin.TryRead(new string('{', 40) + Feature, out _)).IsFalse();
        await Assert.That(SharedPin.TryRead(Feature + new string('{', 40), out _)).IsFalse();
    }

    [Test]
    public async Task What_A_Share_Filled_In_Gives_Way_To_The_Next_But_Not_What_The_Helm_Entered()
    {
        var draft = PinDraft.NewWaypoint(47, 8, CoordinateFormat.Ddm);
        draft.Name = "Mine";
        draft.Description = "Typed";

        draft.Take(new SharedPin("A's", "A's notes", 47, 8));
        draft.Take(new SharedPin(null, null, 47, 8));
        await Assert.That((draft.Name, draft.Description)).IsEqualTo(("Mine", "Typed"));

        draft.Take(new SharedPin("C's", null, 47, 8));
        draft.Name = "Corrected";
        draft.Take(new SharedPin(null, null, 47, 8));
        await Assert.That((draft.Name, draft.Description)).IsEqualTo(("Corrected", "Typed"));
    }

    [Test]
    public async Task A_Text_Too_Long_Or_Too_Deep_Is_Refused()
    {
        await Assert.That(SharedPin.TryRead(Feature + new string(' ', SharedPin.MaxTextLength), out _)).IsFalse();
        await Assert.That(SharedPin.TryRead(string.Concat(Enumerable.Repeat("{\"a\":", 200)) + "1" + new string('}', 200), out _)).IsFalse();
    }

    [Test]
    public async Task Properties_That_Are_Not_Text_Are_Left_Out()
    {
        string text = """{"type":"Feature","geometry":{"type":"Point","coordinates":[8,47]},"properties":{"name":5,"description":"  "}}""";

        await Assert.That(SharedPin.TryRead(text, out var pin)).IsTrue();
        await Assert.That(pin).IsEqualTo(new SharedPin(null, null, 47, 8));
    }
}
