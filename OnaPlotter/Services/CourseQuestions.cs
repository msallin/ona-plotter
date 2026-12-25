using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services;

/// <summary>Course requests whose answer tells more than the caller asks for:
/// every one keeps <see cref="NavigationData.ServerAutoAdvance"/> up to
/// date.</summary>
public static class CourseQuestions
{
    /// <summary>Asks for the server's course, and takes from the answer whether
    /// the server moves routes on by itself.</summary>
    /// <param name="course">The server's course.</param>
    /// <param name="data">Where it is kept.</param>
    public static async Task<ApiResult<ServerCourse>> AskAsync(this ICourseApi course, NavigationData data)
    {
        int revision = data.ServerAutoAdvanceRevision;
        var r = await course.GetCourseAsync();
        if (r.Value is { } answer) data.SeedServerAutoAdvance(answer.AutoAdvance, revision);
        return r;
    }
}
