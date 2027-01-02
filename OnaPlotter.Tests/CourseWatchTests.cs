using System.Net;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Tests.Services.Routes;

namespace OnaPlotter.Tests;

/// <summary>A request about the course that is not to be sent any more: one
/// nobody has a course for, one the helm stopped, and one over a course that
/// another plotter has set. A course this plotter sent itself holds nothing
/// back.</summary>
public class CourseWatchTests
{
    private readonly FakeCourseApi _course = new() { Command = FakeCourseApi.Accepting("clear", "pointIndex") };

    private CourseQueue Queue() => new(_course, new FakeSignalkClient());

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task WithoutTheServersCourse_NothingIsSent(bool asks)
    {
        _course.Course = () => Task.FromResult(ApiResult<ServerCourse>.Fail("offline"));

        var sent = await Queue().RunAsync(async watch =>
        {
            if (asks) await watch.AskAsync();
            return await watch.SendAsync(_ => true, c => c.SetPointIndexAsync(2));
        });

        await Assert.That(sent.Refusal?.Text).IsEqualTo("the server did not tell its course");
        await Assert.That(_course.Calls).IsEmpty();
    }

    [Test]
    public async Task ACourseThatWaits_IsNotSetAfterAStop()
    {
        _course.Course = FakeCourseApi.Answering();
        var queue = Queue();
        var underWay = new TaskCompletionSource<bool>();
        var first = queue.RunAsync(_ => underWay.Task);
        var waiting = queue.SetAsync(default, (47, 8), c => c.SetPointIndexAsync(2));

        await queue.StopAsync();
        underWay.SetResult(true);
        await first;

        await Assert.That((await waiting).Refusal?.Kind).IsEqualTo(RefusalKind.Stopped);
        await Assert.That(_course.Calls).IsEquivalentTo(["clear"]);
    }

    // --- What this plotter sent itself, on a server ---------------------------------------------

    private static readonly (double, double) North = (48, 8), FarNorth = (49, 8), Elsewhere = (45, 8);

    private readonly CourseServer _server = new() { Boat = (46.9, 8) };

    /// <summary>A plotter whose stream tells nothing of what follows: its helm
    /// saw no course.</summary>
    private async Task<(Plotter Ona, SeenLeg Seen)> BehindAsync()
    {
        _server.Store("r1", 47.0, 47.1);
        _server.Store("r2", 50, 51);
        var plotter = await Plotter.OnAsync(_server);
        _server.IsStreamBehind = true;
        return (plotter, SeenLeg.Of(plotter.Client.Data));
    }

    private static Task<ApiResult> GoToAsync(Plotter ona, SeenLeg seen, (double Lat, double Lon) at) =>
        ona.Queue.SetAsync(seen, at, course => course.SetDestinationPositionAsync(at.Lat, at.Lon));

    private static async Task<ApiResult> StartAsync(Plotter ona, SeenLeg seen, string id, CancellationToken ct = default) =>
        (await ona.Requests.StartAsync(id, SavedRoutePoints.PointsOf(ona.Store.GetRoute(id)!), 0, seen, ct)).Course;

    /// <summary>Another plotter on a course to a point, which the stream has told:
    /// its helm saw that.</summary>
    private async Task<(Plotter Ona, SeenLeg Before, SeenLeg Seen)> BehindOnAPointAsync()
    {
        var (ona, none) = await BehindAsync();
        _server.IsStreamBehind = false;
        _server.Go(Elsewhere);
        var seen = SeenLeg.Of(ona.Client.Data);
        _server.IsStreamBehind = true;
        return (ona, none, seen);
    }

    private void SetByAnother(string to)
    {
        if (to == "north") _server.Go(North);
        else _server.Follow(to, 0);
    }

    private static Task<ApiResult> SendAsync(Plotter ona, SeenLeg seen, string to) => to switch
    {
        "north" => GoToAsync(ona, seen, North),
        "far north" => GoToAsync(ona, seen, FarNorth),
        _ => StartAsync(ona, seen, to),
    };

    private bool IsHeadedFor(string to) => to switch
    {
        "north" => _server.ActiveId is null && _server.Next == North,
        "far north" => _server.ActiveId is null && _server.Next == FarNorth,
        _ => _server.ActiveId == to,
    };

    /// <summary>The server carries out what it is sent, but neither that answer
    /// nor the one to the question that follows arrives.</summary>
    private void LoseTheAnswers()
    {
        bool isSent = false;
        _server.Unanswered.Add("PUT");
        _server.Before = name =>
        {
            isSent |= name.StartsWith("PUT", StringComparison.Ordinal);
            return isSent && name == "GET course" ? new(HttpStatusCode.InternalServerError) : null;
        };
    }

    private void AnswerAgain()
    {
        _server.Unanswered.Clear();
        _server.Before = null;
    }

    [Test]
    [Arguments("north", "far north")]
    [Arguments("r1", "r2")]
    [Arguments("north", "r1")]
    [Arguments("r1", "north")]
    public async Task What_Is_Still_Out_Does_Not_Hold_The_Next_Back(string first, string second)
    {
        var (ona, seen) = await BehindAsync();
        using var _ = ona;
        var answered = new TaskCompletionSource();
        _server.Hold = name => name.StartsWith("PUT", StringComparison.Ordinal) ? answered.Task : Task.CompletedTask;

        var one = SendAsync(ona, seen, first);
        var other = SendAsync(ona, seen, second);
        _server.Hold = null;
        answered.SetResult();

        await Assert.That((await one).Success && (await other).Success).IsTrue();
        await Assert.That(IsHeadedFor(second)).IsTrue();
    }

    [Test]
    [Arguments("north")]
    [Arguments("r1")]
    public async Task After_A_Lost_Answer_The_Helm_Can_Try_The_Same_Again(string destination)
    {
        var (ona, seen) = await BehindAsync();
        using var _ = ona;
        LoseTheAnswers();
        await Assert.That((await SendAsync(ona, seen, destination)).IsOutcomeUnknown).IsTrue();
        AnswerAgain();

        await Assert.That((await SendAsync(ona, seen, destination)).Success).IsTrue();
        await Assert.That(IsHeadedFor(destination)).IsTrue();
    }

    // A request without an answer may not have arrived: what the server heads for
    // then can be anyone's, until the stream tells it.
    [Test]
    [Arguments("north", "far north")]
    [Arguments("r1", "north")]
    public async Task After_A_Lost_Answer_Another_Destination_Is_Refused_Until_The_Stream_Tells(string first, string second)
    {
        var (ona, seen) = await BehindAsync();
        using var _ = ona;
        LoseTheAnswers();
        await SendAsync(ona, seen, first);
        AnswerAgain();

        await Assert.That((await SendAsync(ona, seen, second)).Refusal?.Kind).IsEqualTo(RefusalKind.CourseChanged);

        _server.IsStreamBehind = false;
        await Assert.That((await SendAsync(ona, SeenLeg.Of(ona.Client.Data), second)).Success).IsTrue();
    }

    [Test]
    [Arguments("north")]
    [Arguments("r1")]
    public async Task A_Course_Another_Plotter_Set_Is_Not_Replaced_Though_Ours_Never_Arrived(string ours)
    {
        var (ona, _, seen) = await BehindOnAPointAsync();
        using var __ = ona;
        _server.Before = name => name.StartsWith("PUT", StringComparison.Ordinal) ? throw new HttpRequestException("no link") : null;
        await Assert.That((await SendAsync(ona, seen, ours)).Success).IsFalse();
        _server.Before = null;
        SetByAnother(ours);

        var sent = await GoToAsync(ona, seen, FarNorth);

        await Assert.That(sent.Refusal?.Kind).IsEqualTo(RefusalKind.CourseChanged);
        await Assert.That(IsHeadedFor(ours)).IsTrue();
    }

    [Test]
    public async Task A_Start_That_Never_Arrived_After_A_Told_Go_To_Is_Anothers()
    {
        var (ona, seen) = await BehindAsync();
        using var _ = ona;
        _server.IsStreamBehind = false;
        await GoToAsync(ona, seen, North);
        var agreed = SeenLeg.Of(ona.Client.Data);
        _server.IsStreamBehind = true;
        _server.Before = name => name.StartsWith("PUT", StringComparison.Ordinal) ? throw new HttpRequestException("no link") : null;
        await StartAsync(ona, agreed, "r1");
        _server.Before = null;
        _server.Follow("r1", 0);

        await Assert.That((await GoToAsync(ona, agreed, FarNorth)).Refusal?.Kind).IsEqualTo(RefusalKind.CourseChanged);
        await Assert.That(_server.ActiveId).IsEqualTo("r1");
    }

    // The server took ours, and the stream tells only what was set back after it.
    [Test]
    public async Task The_Course_Set_Back_Before_Ours_Was_Told_Ends_The_Memory()
    {
        var (ona, _, seen) = await BehindOnAPointAsync();
        using var __ = ona;
        await GoToAsync(ona, seen, North);
        _server.Go(Elsewhere);
        _server.IsStreamBehind = false;
        _server.IsStreamBehind = true;
        _server.Go(North);

        await Assert.That((await GoToAsync(ona, seen, FarNorth)).Refusal?.Kind).IsEqualTo(RefusalKind.CourseChanged);
    }

    [Test]
    [Arguments("north")]
    [Arguments("r1")]
    public async Task A_Course_Another_Plotter_Set_In_Between_Is_Not_Replaced(string first)
    {
        var (ona, seen) = await BehindAsync();
        using var _ = ona;
        await SendAsync(ona, seen, first);
        _server.Go(Elsewhere);

        var sent = await SendAsync(ona, seen, "far north");

        await Assert.That(sent.Refusal?.Kind).IsEqualTo(RefusalKind.CourseChanged);
        await Assert.That(_server.Next).IsEqualTo(Elsewhere);
    }

    // After a Stop the same course is somebody else's.
    [Test]
    public async Task What_Was_Stopped_And_Set_Again_Elsewhere_Is_Not_Replaced()
    {
        var (ona, seen) = await BehindAsync();
        using var _ = ona;
        await GoToAsync(ona, seen, North);
        await ona.Queue.StopAsync();
        _server.Go(North);

        await Assert.That((await GoToAsync(ona, seen, FarNorth)).Refusal?.Kind).IsEqualTo(RefusalKind.CourseChanged);
    }

    // The Stop cleared the course, though its answer says nothing of it.
    [Test]
    public async Task A_Stop_Whose_Answer_Is_Lost_Ends_The_Memory()
    {
        var (ona, _, seen) = await BehindOnAPointAsync();
        using var __ = ona;
        await StartAsync(ona, seen, "r1");
        _server.Unanswered.Add("DELETE");
        await Assert.That((await ona.Queue.StopAsync()).IsOutcomeUnknown).IsTrue();
        _server.Unanswered.Clear();
        _server.Follow("r1", 0);

        await Assert.That((await GoToAsync(ona, seen, FarNorth)).Refusal?.Kind).IsEqualTo(RefusalKind.CourseChanged);
        await Assert.That(_server.ActiveId).IsEqualTo("r1");
    }

    [Test]
    public async Task A_Stop_Answered_Late_Keeps_What_Was_Sent_After_It()
    {
        var (ona, _, seen) = await BehindOnAPointAsync();
        using var __ = ona;
        var answered = new TaskCompletionSource();
        _server.HoldAnswer = name => name == "DELETE course" ? answered.Task : Task.CompletedTask;
        var stop = ona.Queue.StopAsync();
        await GoToAsync(ona, seen, North);
        answered.SetResult();
        await Assert.That((await stop).Success).IsTrue();

        await Assert.That((await GoToAsync(ona, seen, FarNorth)).Success).IsTrue();
        await Assert.That(_server.Next).IsEqualTo(FarNorth);
    }

    [Test]
    public async Task A_Go_To_Whose_Answer_Was_Lost_Counts_When_The_Server_Heads_There()
    {
        var (ona, seen) = await BehindAsync();
        using var _ = ona;
        _server.Unanswered.Add("PUT destination");

        await Assert.That(await GoToAsync(ona, seen, North)).IsEqualTo(ApiResult.Ok);

        // This one never arrived.
        _server.Before = name => name == "PUT destination" ? throw new HttpRequestException("no link") : null;
        await Assert.That((await GoToAsync(ona, seen, FarNorth)).Success).IsFalse();
        await Assert.That(_server.Next).IsEqualTo(North);
    }

    [Test]
    public async Task A_Course_The_Stream_Tells_Right_Before_The_Request_Is_Not_Replaced()
    {
        var (ona, seen) = await BehindAsync();
        using var _ = ona;
        _server.Before = name =>
        {
            if (name != "GET course") return null;
            var answer = _server.CourseNow();
            _server.IsStreamBehind = false;
            _server.Go(Elsewhere);
            return answer;
        };

        var sent = await GoToAsync(ona, seen, North);

        await Assert.That(sent.Refusal?.Kind).IsEqualTo(RefusalKind.CourseChanged);
        await Assert.That(_server.Changes).IsEmpty();
    }

    // The memory of what was sent is for a course the helm could not see yet. Once
    // the stream has told it, the same destination set again is somebody else's.
    [Test]
    [Arguments("north", "r2")]
    [Arguments("r1", "r2")]
    public async Task A_Course_Set_Again_By_Another_Plotter_Is_Not_Replaced(string ours, string theirs)
    {
        var (ona, seen) = await BehindAsync();
        using var _ = ona;
        _server.IsStreamBehind = false;
        await Assert.That((await SendAsync(ona, seen, ours)).Success).IsTrue();
        _server.Follow(theirs, 0);
        var agreed = SeenLeg.Of(ona.Client.Data);
        _server.IsStreamBehind = true;
        SetByAnother(ours);

        var sent = await GoToAsync(ona, agreed, FarNorth);

        await Assert.That(sent.Refusal?.Kind).IsEqualTo(RefusalKind.CourseChanged);
        await Assert.That(IsHeadedFor(ours)).IsTrue();
    }

    [Test]
    [Arguments("north")]
    [Arguments("r1")]
    public async Task The_Course_Before_Ours_Told_After_It_Ends_The_Memory(string ours)
    {
        var (ona, _, seen) = await BehindOnAPointAsync();
        using var __ = ona;
        await SendAsync(ona, seen, ours);
        _server.IsStreamBehind = false;
        _server.Go(Elsewhere);
        _server.IsStreamBehind = true;
        SetByAnother(ours);

        var sent = await GoToAsync(ona, seen, FarNorth);

        await Assert.That(sent.Refusal?.Kind).IsEqualTo(RefusalKind.CourseChanged);
        await Assert.That(IsHeadedFor(ours)).IsTrue();
    }

    // Ours may never be told: the request need not have arrived.
    [Test]
    [Arguments("north")]
    [Arguments("r1")]
    public async Task Another_Destination_Told_First_Ends_The_Memory(string ours)
    {
        var (ona, seen) = await BehindAsync();
        using var _ = ona;
        LoseTheAnswers();
        await SendAsync(ona, seen, ours);
        AnswerAgain();
        _server.IsStreamBehind = false;
        _server.Go(Elsewhere);
        _server.IsStreamBehind = true;
        SetByAnother(ours);

        var sent = await GoToAsync(ona, seen, FarNorth);

        await Assert.That(sent.Refusal?.Kind).IsEqualTo(RefusalKind.CourseChanged);
        await Assert.That(IsHeadedFor(ours)).IsTrue();
    }

    [Test]
    public async Task The_Stream_Telling_An_Earlier_One_Of_Ours_Holds_Nothing_Back()
    {
        var (ona, seen) = await BehindAsync();
        using var _ = ona;
        await GoToAsync(ona, seen, North);
        await GoToAsync(ona, seen, FarNorth);
        ona.Client.Data.ApplyCourseNextPointPosition(North.Item1, North.Item2);
        ona.Client.RaiseDataChanged();

        await Assert.That((await GoToAsync(ona, seen, Elsewhere)).Success).IsTrue();
    }

    [Test]
    public async Task A_Go_To_After_A_Start_Given_Up_While_It_Was_Out_Is_Refused()
    {
        var (ona, seen) = await BehindAsync();
        using var _ = ona;
        using var givenUp = new CancellationTokenSource();
        _server.Before = name =>
        {
            if (!name.StartsWith("PUT activeRoute", StringComparison.Ordinal)) return null;
            _server.Follow("r1", 0);
            givenUp.Cancel();
            throw new OperationCanceledException(givenUp.Token);
        };
        await Assert.That(() => StartAsync(ona, seen, "r1", givenUp.Token)).Throws<OperationCanceledException>();
        _server.Before = null;

        await Assert.That((await GoToAsync(ona, seen, North)).Refusal?.Kind).IsEqualTo(RefusalKind.CourseChanged);
    }

    [Test]
    public async Task A_Start_Given_Up_Before_It_Was_Sent_Is_Not_Ours()
    {
        var (ona, seen) = await BehindAsync();
        using var _ = ona;
        using var givenUp = new CancellationTokenSource();
        _server.Before = name =>
        {
            if (name == "GET course") givenUp.Cancel();
            return null;
        };
        await Assert.That(() => StartAsync(ona, seen, "r1", givenUp.Token)).Throws<OperationCanceledException>();
        _server.Before = null;
        _server.Follow("r1", 0);

        await Assert.That((await GoToAsync(ona, seen, North)).Refusal?.Kind).IsEqualTo(RefusalKind.CourseChanged);
        await Assert.That(_server.Changes).IsEmpty();
    }

    [Test]
    public async Task The_Copy_Of_A_Route_Ended_Early_Holds_Nothing_Back()
    {
        _server.Store("long", 47.0, 47.1, 47.2);
        _server.Follow("long", 0);
        using var ona = await Plotter.OnAsync(_server);
        var seen = SeenLeg.Of(ona.Client.Data);
        var shown = ona.Shown();
        _server.IsStreamBehind = true;
        await Assert.That((await ona.End.EndAtAsync(shown, 1)).IsEnded).IsTrue();

        await Assert.That((await GoToAsync(ona, seen, North)).Success).IsTrue();
        await Assert.That(_server.Next).IsEqualTo(North);
    }
}
