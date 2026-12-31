using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class SharedPinTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 26, 16, 5, 33, TimeSpan.FromHours(2));
    private static readonly ShareStamp Nobody = new(new(null, " ", null), At);

    private const string Feature =
        """{"type":"Feature","geometry":{"type":"Point","coordinates":[-77.0,26.6]},"properties":{"name":"Good holding"}}""";

    [Test]
    public async Task A_Shared_Mob_Is_Read_Back_As_Its_Name_Description_And_Exact_Position()
    {
        var mob = new SignalkWaypoint { Name = "MOB 12:58:30", Description = "Red jacket\nport side", IsMob = true, IsMobActive = true };

        string text = SharedPin.Text(mob, 26.6412345678, -77.0123456789, Nobody);

        await Assert.That(text).DoesNotContain("isMob");
        await Assert.That(SharedPin.TryRead(text, out var pin)).IsTrue();
        await Assert.That(pin).IsEqualTo(new SharedPin("MOB 12:58:30", "Red jacket\nport side", 26.6412345678, -77.0123456789, "Shared 2026-12-26 14:05 UTC"));
    }

    [Test]
    public async Task A_Shared_Notes_Title_Is_The_Name()
    {
        var note = new SignalkNote { Title = "Fuel dock", Description = "VHF 16" };

        await Assert.That(SharedPin.TryRead(SharedPin.Text(note, 26.5, -77.1, Nobody), out var pin)).IsTrue();
        await Assert.That(pin).IsEqualTo(new SharedPin("Fuel dock", "VHF 16", 26.5, -77.1, "Shared 2026-12-26 14:05 UTC"));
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
        string text = SharedPin.Text(new SignalkWaypoint(), 47, sent, Nobody);

        await Assert.That(SharedPin.TryRead(text, out var pin)).IsTrue();
        await Assert.That(pin!.Lon).IsEqualTo(read).Within(1e-9);
    }

    [Test]
    public async Task A_Name_Is_One_Line_Of_Limited_Length()
    {
        string text = SharedPin.Text(new SignalkWaypoint { Name = "Bad\r\nplace\u0007\u202e  " + new string('x', 200) }, 47, 8, Nobody);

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

        draft.Take(new SharedPin("A's", "A's notes", 47, 8, "From A"));
        draft.Take(new SharedPin(null, null, 47, 8, "From B"));
        await Assert.That((draft.Name, draft.Description)).IsEqualTo(("Mine", "Typed\nFrom B"));

        draft.Take(new SharedPin("C's", null, 47, 8, null));
        draft.Name = "Corrected";
        draft.Take(new SharedPin(null, null, 47, 8, null));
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

    [Test]
    [Arguments("Ona", "269123456", "HE1234", "From Ona (MMSI 269123456, call sign HE1234), shared 2026-12-26 14:05 UTC")]
    [Arguments("Ona", null, null, "From Ona, shared 2026-12-26 14:05 UTC")]
    [Arguments(null, "269123456", "HE1234", "From MMSI 269123456, call sign HE1234, shared 2026-12-26 14:05 UTC")]
    [Arguments(null, null, "HE1234", "From call sign HE1234, shared 2026-12-26 14:05 UTC")]
    public async Task The_Sender_And_The_Time_Of_Sharing_Are_A_Line_Of_What_Is_Known(
        string? name, string? mmsi, string? callSign, string line)
    {
        var waypoint = new SignalkWaypoint { Name = "Dock", CreatedAt = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc) };

        string text = SharedPin.Text(waypoint, 47, 8, new ShareStamp(new(name, mmsi, callSign), At));

        await Assert.That(text).Contains("\"createdAt\": \"2025-01-02T03:04:05.0000000Z\"");
        await Assert.That(text).Contains("\"sharedAt\": \"2026-12-26T14:05:33.0000000Z\"");
        await Assert.That(SharedPin.TryRead(text, out var pin)).IsTrue();
        await Assert.That(pin!.From).IsEqualTo(line);
    }

    [Test]
    public async Task An_Unknown_Vessel_Has_No_SharedBy()
    {
        await Assert.That(SharedPin.Text(new SignalkWaypoint(), 47, 8, Nobody)).DoesNotContain("sharedBy");
    }

    [Test]
    [Arguments("""{"name":"Bad\r\nBoat\u0007\u202e  x","mmsi":"12 34","callSign":5}""", "From Bad Boat x")]
    [Arguments("""{"name":"0123456789012345678901234567890123456789TOOLONG","mmsi":"1234567890"}""", "From 0123456789012345678901234567890123456789")]
    [Arguments("""{"name":"\n\t"}""", null)]
    [Arguments("""{"name":"\u200e\u200f"}""", null)]
    [Arguments("""{"name":"\u200e  Ona  \n  two"}""", "From Ona two")]
    [Arguments("\"Ona\"", null)]
    public async Task What_A_Sender_Says_Of_Itself_Is_Cut_To_Size(string sharedBy, string? line)
    {
        string text = """{"type":"Feature","geometry":{"type":"Point","coordinates":[8,47]},"properties":{"sharedAt":"soon","sharedBy":"""
            + sharedBy + "}}";

        await Assert.That(SharedPin.TryRead(text, out var pin)).IsTrue();
        await Assert.That(pin!.From).IsEqualTo(line);
    }

    [Test]
    public async Task Only_The_Senders_Line_As_A_Whole_Is_Taken_For_It()
    {
        var draft = PinDraft.NewWaypoint(47, 8, CoordinateFormat.Ddm);
        draft.Description = "From Anna's list";

        draft.Take(new SharedPin(null, null, 47, 8, "From Ann"));
        await Assert.That(draft.Description).IsEqualTo("From Anna's list\nFrom Ann");

        draft.Description += "\nasked From Ann";
        draft.Take(new SharedPin(null, null, 47, 8, "From B"));
        await Assert.That(draft.Description).IsEqualTo("From Anna's list\nasked From Ann\nFrom B");
    }

    [Test]
    [Arguments("2026-12-26T14:05:00Z", "Shared 2026-12-26 14:05 UTC")]
    [Arguments("2026-12-26T16:05+02:00", "Shared 2026-12-26 14:05 UTC")]
    [Arguments("2026-12-26T14:05:00.1234567", "Shared 2026-12-26 14:05 UTC")]
    [Arguments("14:05", null)]
    [Arguments("March 3", null)]
    [Arguments("1/2/2026", null)]
    [Arguments("2026-12-26", null)]
    public async Task Only_A_Time_Written_Out_In_Full_Is_Taken_Over(string sharedAt, string? line)
    {
        string text = """{"type":"Feature","geometry":{"type":"Point","coordinates":[8,47]},"properties":{"sharedAt":"""
            + $"\"{sharedAt}\"}}}}";

        await Assert.That(SharedPin.TryRead(text, out var pin)).IsTrue();
        await Assert.That(pin!.From).IsEqualTo(line);
    }

    [Test]
    public async Task Half_A_Surrogate_Pair_Is_No_Text_And_The_Rest_Is_Read()
    {
        string text = """{"type":"Feature","geometry":{"type":"Point","coordinates":[8,47]},"properties":{"name":"\ud800","description":"Sand","sharedBy":{"name":"\ud800","callSign":"HE1234"}}}""";

        await Assert.That(SharedPin.TryRead(text, out var pin)).IsTrue();
        await Assert.That(pin).IsEqualTo(new SharedPin(null, "Sand", 47, 8, "From call sign HE1234"));
    }

    [Test]
    public async Task The_Senders_Line_Goes_Under_The_Description_Once_And_Gives_Way_To_The_Next()
    {
        var draft = PinDraft.NewWaypoint(47, 8, CoordinateFormat.Ddm);
        draft.Description = "Typed";

        draft.Take(new SharedPin(null, null, 47, 8, "From A"));
        draft.Take(new SharedPin(null, null, 47, 8, "From A"));
        await Assert.That(draft.Description).IsEqualTo("Typed\nFrom A");

        draft.Take(new SharedPin(null, null, 47, 8, "From B"));
        await Assert.That(draft.Description).IsEqualTo("Typed\nFrom B");

        // Blank lines go with the line that goes, the text before stays.
        draft.Description = "  Typed\n\nFrom B";
        draft.Take(new SharedPin(null, null, 47, 8, "From C"));
        await Assert.That(draft.Description).IsEqualTo("  Typed\nFrom C");
        draft.Take(new SharedPin(null, " Sand\n", 47, 8, "From C"));
        await Assert.That(draft.Description).IsEqualTo(" Sand\nFrom C");

        // As saved by one plotter and shared on.
        draft.Take(new SharedPin(null, "Sand\nFrom A", 47, 8, "From A"));
        await Assert.That(draft.Description).IsEqualTo("Sand\nFrom A");
        // With the line ends of another system.
        draft.Take(new SharedPin(null, "From A\r\nSand", 47, 8, "From A"));
        await Assert.That(draft.Description).IsEqualTo("From A\r\nSand");
    }

    [Test]
    public async Task An_Empty_Description_Is_Not_Shared() =>
        await Assert.That(SharedPin.Text(new SignalkWaypoint { Name = "A", Description = "" }, 47, 8, Nobody))
            .DoesNotContain("description");

    [Test]
    [Arguments(Feature, true)]
    [Arguments("47 38 N", false)]
    public async Task A_Text_That_Says_It_Is_A_Feature_Is_Known_As_One(string text, bool isOne) =>
        await Assert.That(SharedPin.HoldsFeature(text)).IsEqualTo(isOne);

    [Test]
    public async Task The_Longest_Text_Looked_At_Is_Read() =>
        await Assert.That(SharedPin.TryRead(Feature.PadRight(SharedPin.MaxTextLength), out _)).IsTrue();

    [Test]
    public async Task What_Is_Not_A_Point_Feature_Beside_One_Is_Passed_Over()
    {
        const string Line = """{"type":"Feature","geometry":{"type":"LineString","coordinates":[[8,47],[9,47]]}}""";
        const string Bare = """{"geometry":{"type":"Point","coordinates":[8,47]}}""";

        await Assert.That(SharedPin.TryRead(Line + Bare + Feature, out var pin)).IsTrue();
        await Assert.That(pin!.Name).IsEqualTo("Good holding");
        await Assert.That(SharedPin.TryRead(Bare, out _)).IsFalse();
    }

    [Test]
    // No room for both halves of the sign: it goes whole.
    [Arguments(99, "\U0001F6A2", "")]
    [Arguments(98, "\U0001F6A2", "\U0001F6A2")]
    public async Task A_Name_Is_Not_Cut_Inside_A_Character(int before, string sign, string kept)
    {
        string text = SharedPin.Text(new SignalkWaypoint { Name = new string('x', before) + sign }, 47, 8, Nobody);

        await Assert.That(SharedPin.TryRead(text, out var pin)).IsTrue();
        await Assert.That(pin!.Name).IsEqualTo(new string('x', before) + kept);
    }

    [Test]
    [Arguments("Anchor \u200b", "Anchor")]
    [Arguments("\u200b\u202e", null)]
    public async Task What_Cannot_Be_Seen_Leaves_No_Trace_In_A_Name(string sent, string? read)
    {
        string text = SharedPin.Text(new SignalkWaypoint { Name = sent }, 47, 8, Nobody);

        await Assert.That(SharedPin.TryRead(text, out var pin)).IsTrue();
        await Assert.That(pin!.Name).IsEqualTo(read);
    }
}
