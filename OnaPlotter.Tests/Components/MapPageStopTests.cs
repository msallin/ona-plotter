using System.Net;
using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Tests.Services.Routes;

namespace OnaPlotter.Tests.Components;

/// <summary>Stop Navigation on the Map page and its Undo: what the helm is told
/// of a stop or an Undo that did not go through. When a stop ends is in
/// StopNavigationFlowTests.</summary>
public class MapPageStopTests
{
    private readonly CourseServer _course = new() { Boat = (47.0, 8.0) };

    /// <summary>The page with a course to a point.</summary>
    private async Task<MapPageFixture> UnderWayAsync()
    {
        _course.Go((48.0, 8.0));
        var page = new MapPageFixture
        {
            Answer = r => r.RequestUri!.AbsolutePath.Contains("/navigation/course")
                ? _course.Http.SendAsync(new(r.Method, r.RequestUri) { Content = r.Content }) : null,
        };
        await page.RenderAsync();
        await TellCourseAsync(page);
        return page;
    }

    private Task TellCourseAsync(MapPageFixture page) => page.ReceiveAsync("vessels.self",
        ("navigation.position", """{"latitude":47,"longitude":8}"""),
        _course.Next is null ? ("navigation.course.nextPoint", "null")
            : ("navigation.course.nextPoint.position", """{"latitude":48,"longitude":8}"""));

    private static Task StopAsync(MapPageFixture page) =>
        page.Cut.InvokeAsync(() => page.Cut.FindComponent<MapControls>().Instance.OnStopNavigation.InvokeAsync());

    private static Task UndoAsync(MapPageFixture page) =>
        page.Cut.InvokeAsync(() => page.Toasts.Active.Single(t => t.ActionLabel == "Undo").Action!());

    [Test]
    public async Task A_Stop_From_The_Chart_Menu_Closes_It_And_Undo_Brings_The_Course_Back()
    {
        await using var page = await UnderWayAsync();
        await page.OpenContextMenuAsync();

        await page.ClickAsync("Stop navigation", ".map-context-menu");

        await Assert.That(page.Cut.FindAll(".map-context-menu")).IsEmpty();
        await Assert.That(_course.Next).IsNull();
        await UndoAsync(page);
        await Assert.That(_course.Next).IsEqualTo((48.0, 8.0));
        await Assert.That(page.Told.Last()).IsEqualTo("Navigation restored");
    }

    [Test]
    public async Task A_Chart_Opened_While_A_Stop_Is_Out_Shows_The_Route_Dimmed()
    {
        await using var page = await UnderWayAsync();
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _course.Hold = _ => answered.Task;
        var stop = StopAsync(page);
        await page.LeaveAsync();
        int dims = Dims();

        await page.OpenAsync();
        await page.ReadyAsync();

        await page.Until(() => Dims() == dims + 1);
        answered.SetResult();
        await stop;

        int Dims() => page.Log.Count(c => c.Function == "SetActiveRouteStopping" && c.Arguments[0] is true);
    }

    [Test]
    public async Task A_Second_Stop_While_One_Is_Out_Says_So_And_Sends_Nothing()
    {
        await using var page = await UnderWayAsync();
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _course.Hold = _ => answered.Task;
        var first = StopAsync(page);

        await StopAsync(page);

        await Assert.That(page.Told).IsEquivalentTo(["Stop navigation already in progress"]);
        answered.SetResult();
        await first;
        await Assert.That(_course.Changes).IsEquivalentTo(["DELETE course"]);
    }

    [Test]
    [Arguments("connection reset", "connection reset")]
    [Arguments("", "server rejected")]
    public async Task A_Stop_That_Failed_Says_Why(string error, string told)
    {
        await using var page = await UnderWayAsync();
        _course.Before = _ => throw new HttpRequestException(error);

        await StopAsync(page);

        await Assert.That(page.Toasts.Active.Select(t => (t.Message, t.Level)))
            .IsEquivalentTo([($"Stop navigation failed: {told}", ToastLevel.Error)]);
    }

    [Test]
    [Arguments(true, "connection reset", "Undo failed: connection reset - navigation stays stopped")]
    [Arguments(false, "", "Undo failed: server rejected - still navigating")]
    public async Task An_Undo_That_Failed_Says_Whether_The_Boat_Still_Navigates(bool stopLanded, string error, string told)
    {
        await using var page = await UnderWayAsync();
        await StopAsync(page);
        if (stopLanded) await TellCourseAsync(page);
        _course.Before = name => name.StartsWith("PUT") ? throw new HttpRequestException(error) : null;

        await UndoAsync(page);

        await Assert.That(page.Told.Last()).IsEqualTo(told);
    }
}
