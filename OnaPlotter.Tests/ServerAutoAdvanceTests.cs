using OnaPlotter.Services;
using System.Text.Json;
using OnaPlotter.Models;

namespace OnaPlotter.Tests;

/// <summary>What the server tells of moving routes on by itself, and which
/// answer counts.</summary>
public class ServerAutoAdvanceTests
{
    [Test]
    [Arguments("""{"autoAdvance":"off"}""", "off", RouteAdvanceMode.Off, false)]
    [Arguments("""{"autoAdvance":"arrivalCircle"}""", "arrivalCircle", RouteAdvanceMode.ArrivalCircle, true)]
    [Arguments("""{"autoAdvance":"perpendicular"}""", "perpendicular", RouteAdvanceMode.Perpendicular, true)]
    [Arguments("""{"autoAdvance":"either"}""", "either", RouteAdvanceMode.Either, true)]
    // A later server's: it has the setting, so it may move the route on.
    [Arguments("""{"autoAdvance":"eta"}""", "eta", null, true)]
    [Arguments("""{"autoAdvance":true}""", "true", null, true)]
    [Arguments("""{"autoAdvance":"\ud800"}""", "\"\\ud800\"", null, true)]
    [Arguments("""{"autoAdvance":null}""", null, null, false)]
    [Arguments("{}", null, null, false)]
    public async Task Read_TellsTheModeAndWhoMovesOn(string course, string? raw, RouteAdvanceMode? mode, bool advances)
    {
        using var doc = JsonDocument.Parse(course);
        var read = ServerAutoAdvance.Read(doc.RootElement)!;

        await Assert.That((read.IsPresent, read.Raw, read.Mode, read.AdvancesRoutes)).IsEqualTo((raw is not null, raw, mode, advances));
        if (mode is { } known) await Assert.That(ServerAutoAdvance.WireName(known)).IsEqualTo(raw);
    }

    [Test]
    public async Task Read_AnAnswerThatIsNoCourse_TellsNothing()
    {
        using var doc = JsonDocument.Parse("[]");
        await Assert.That(ServerAutoAdvance.Read(doc.RootElement)).IsNull();
    }

    [Test]
    public async Task AnAnswerOlderThanTheStream_IsDropped()
    {
        var data = new NavigationData(TestClock.New());
        int asked = data.ServerAutoAdvanceRevision;
        data.ApplyString("navigation.course.autoAdvance", "either");

        await Assert.That(data.SeedServerAutoAdvance(ServerAutoAdvance.Absent, asked)).IsFalse();
        await Assert.That(data.ServerAutoAdvance?.Mode).IsEqualTo(RouteAdvanceMode.Either);
    }

    /// <summary>The course was asked for just before the helm changed the
    /// setting, and answers after.</summary>
    [Test]
    public async Task AnAnswerOlderThanAnAcceptedChange_IsDropped()
    {
        var data = new NavigationData(TestClock.New());
        data.ApplyString("navigation.course.autoAdvance", "off");
        int asked = data.ServerAutoAdvanceRevision;
        data.AcceptServerAutoAdvance(ServerAutoAdvance.Of(RouteAdvanceMode.Either), data.ServerAutoAdvanceRevision);

        await Assert.That(data.SeedServerAutoAdvance(ServerAutoAdvance.Of(RouteAdvanceMode.Off), asked)).IsFalse();
        await Assert.That(data.ServerAutoAdvance?.Mode).IsEqualTo(RouteAdvanceMode.Either);
    }

    [Test]
    public async Task AnAnswerNewerThanWhatTheStreamTold_Counts()
    {
        var data = new NavigationData(TestClock.New());
        data.ApplyString("navigation.course.autoAdvance", "either");
        var course = new FakeCourseApi { Course = FakeCourseApi.Answering() };

        await course.AskAsync(data);

        await Assert.That(data.ServerAutoAdvance).IsEqualTo(ServerAutoAdvance.Absent);
    }

    [Test]
    public async Task AnAnswerOfAConnectionThatEnded_IsDropped()
    {
        var data = new NavigationData(TestClock.New());
        int asked = data.ServerAutoAdvanceRevision;
        data.EndConnection();

        await Assert.That(data.SeedServerAutoAdvance(ServerAutoAdvance.Absent, asked)).IsFalse();
        await Assert.That(data.ServerAutoAdvance).IsNull();
    }

    [Test]
    public async Task TheSetting_OutlivesTheCourseAndTheConnection()
    {
        var data = new NavigationData(TestClock.New());
        data.ApplyString("navigation.course.autoAdvance", "off");
        data.ClearCourse();
        data.EndConnection();
        await Assert.That(data.ServerAutoAdvance?.Mode).IsEqualTo(RouteAdvanceMode.Off);
    }
}
