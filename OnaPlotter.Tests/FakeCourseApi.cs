using System.Globalization;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// A course API that notes every request and answers only what the test set up:
/// anything else throws, so that no test passes over a request that should not
/// have been sent. Where a test needs the server's behaviour, there is
/// <see cref="Services.Routes.CourseServer"/>.
/// </summary>
internal sealed class FakeCourseApi : ICourseApi
{
    /// <summary>The commands sent, oldest first: "clear", "restart" or
    /// "verb=arguments", such as "pointIndex=4".</summary>
    public List<string> Calls { get; } = [];

    /// <summary>How often the course was asked for.</summary>
    public int Asked { get; private set; }

    /// <summary>The answer to a question about the course.</summary>
    public Func<Task<ApiResult<ServerCourse>>>? Course { get; set; }

    /// <summary>The answer to a command, by its entry in <see cref="Calls"/>;
    /// null for one that is not expected.</summary>
    public Func<string, Task<ApiResult>?>? Command { get; set; }

    /// <summary>A <see cref="Command"/> that takes these verbs.</summary>
    public static Func<string, Task<ApiResult>?> Accepting(params string[] verbs) =>
        call => verbs.Contains(call.Split('=')[0]) ? Task.FromResult(ApiResult.Ok) : null;

    /// <summary>A <see cref="Course"/> of a server that does not move routes on
    /// by itself.</summary>
    public static Func<Task<ApiResult<ServerCourse>>> Answering(ActiveRoutePoint? route = null,
        (double, double)? next = null) =>
        () => Task.FromResult(ApiResult<ServerCourse>.Ok(new(route, ServerAutoAdvance.Absent, next)));

    public Task<ApiResult<ServerCourse>> GetCourseAsync(CancellationToken ct = default)
    {
        Asked++;
        return Course?.Invoke() ?? throw new NotSupportedException("course");
    }

    public Task<ApiResult> SetDestinationAsync(string waypointId, CancellationToken ct = default) =>
        Send($"destination={waypointId}");

    public Task<ApiResult> SetDestinationPositionAsync(double latitude, double longitude, CancellationToken ct = default) =>
        Send(string.Create(CultureInfo.InvariantCulture, $"destinationPosition={latitude} {longitude}"));

    public Task<ApiResult> SetActiveRouteAsync(string routeId, int pointIndex = 0, bool reverse = false,
        CancellationToken ct = default) => Send($"activeRoute={routeId} {pointIndex} {reverse}");

    public Task<ApiResult> ReplaceActiveRouteAsync(string routeId, int pointIndex, CancellationToken ct = default) =>
        Send($"replaceRoute={routeId} {pointIndex}");

    public Task<ApiResult> SetPointIndexAsync(int pointIndex, CancellationToken ct = default) =>
        Send($"pointIndex={pointIndex}");

    public Task<ApiResult> RestartAsync(CancellationToken ct = default) => Send("restart");

    public Task<ApiResult> SetAutoAdvanceAsync(RouteAdvanceMode mode, CancellationToken ct = default) =>
        Send($"autoAdvance={mode}");

    public Task<ApiResult> ClearAsync(CancellationToken ct = default) => Send("clear");

    private Task<ApiResult> Send(string call)
    {
        Calls.Add(call);
        return Command?.Invoke(call) ?? throw new NotSupportedException(call);
    }
}
