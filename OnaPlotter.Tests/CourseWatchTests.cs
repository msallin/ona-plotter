using OnaPlotter.Services;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>A request about the course that is not to be sent any more: one
/// nobody has a course for, and one the helm stopped.</summary>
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
        var queue = Queue();
        var underWay = new TaskCompletionSource<bool>();
        var first = queue.RunAsync(_ => underWay.Task);
        var waiting = queue.SetAsync(c => c.SetPointIndexAsync(2));

        await queue.StopAsync();
        underWay.SetResult(true);
        await first;

        await Assert.That((await waiting).Refusal?.Kind).IsEqualTo(RefusalKind.Stopped);
        await Assert.That(_course.Calls).IsEquivalentTo(["clear"]);
    }
}
