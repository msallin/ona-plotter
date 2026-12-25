using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services;

/// <summary>Course requests whose answer tells about the server's route advance:
/// every one keeps <see cref="NavigationData.ServerAutoAdvance"/> up to
/// date.</summary>
public static class CourseQuestions
{
    /// <summary>Asks for the server's course, and takes from the answer whether
    /// the server moves routes on by itself. No answer changes nothing: a
    /// question on a bad link says little about the server, and forgetting the
    /// setting would silence the arrivals it tells by moving on. The read on
    /// connect decides what still counts of an earlier connection.</summary>
    /// <param name="course">The server's course.</param>
    /// <param name="data">Where it is kept.</param>
    public static async Task<ApiResult<ServerCourse>> AskAsync(this ICourseApi course, NavigationData data)
    {
        int revision = data.ServerAutoAdvanceRevision;
        var r = await course.GetCourseAsync();
        if (r.Value is { } answer) data.SeedServerAutoAdvance(answer.AutoAdvance, revision);
        return r;
    }

    /// <summary>Sets when the server moves routes on by itself. Once it agrees,
    /// the choice counts at once: the stream tells it up to a subscription
    /// period later. What the stream told meanwhile is newer and
    /// stays.</summary>
    /// <param name="course">The server's course.</param>
    /// <param name="data">Where it is kept.</param>
    /// <param name="mode">The helm's choice.</param>
    public static async Task<ApiResult> ChangeAutoAdvanceAsync(this ICourseApi course, NavigationData data, RouteAdvanceMode mode)
    {
        int revision = data.ServerAutoAdvanceRevision;
        var r = await course.SetAutoAdvanceAsync(mode);
        if (r.Success) data.AcceptServerAutoAdvance(ServerAutoAdvance.Of(mode), revision);
        return r;
    }
}
