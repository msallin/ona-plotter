using System.Net;
using AngleSharp.Html.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Components.Settings;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests.Components;

/// <summary>Who moves the route on, on the Settings page: the server's own
/// setting where it has one, else this plotter's switch.</summary>
public class RouteAdvanceCardTests
{
    private const string AutoAdvance = "navigation.course.autoAdvance";

    /// <summary>Answers a change when the test says.</summary>
    private sealed class FakeCourseApi : ICourseApi
    {
        public List<RouteAdvanceMode> Sent { get; } = [];
        public TaskCompletionSource<ApiResult> Answer { get; } = new();

        public Task<ApiResult> SetAutoAdvanceAsync(RouteAdvanceMode mode, CancellationToken ct = default)
        {
            Sent.Add(mode);
            return Answer.Task;
        }

        public Task<ApiResult<ServerCourse>> GetCourseAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetDestinationAsync(string waypointId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetDestinationPositionAsync(double latitude, double longitude, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetActiveRouteAsync(string routeId, int pointIndex = 0, bool reverse = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> ReplaceActiveRouteAsync(string routeId, int pointIndex, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> RestartAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetPointIndexAsync(int pointIndex, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> ClearAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Rig : IDisposable
    {
        private readonly BunitContext _ctx = new();
        public FakeSignalkClient Client { get; } = new();
        public FakeCourseApi Api { get; } = new();
        public FakeSettings Settings { get; } = new();
        public FakeToastService Toasts { get; } = new();
        public IRenderedComponent<RouteAdvanceCard> Card { get; }

        /// <param name="told">What the server told; null while it has not, empty
        /// if it has no such setting.</param>
        /// <param name="api">In place of <see cref="Api"/>.</param>
        public Rig(string? told, ICourseApi? api = null)
        {
            Client.Connect();
            if (told is { Length: 0 }) Client.Data.SeedServerAutoAdvance(ServerAutoAdvance.Absent, Client.Data.ServerAutoAdvanceRevision);
            else if (told is not null) Client.Data.ApplyString(AutoAdvance, told);
            _ctx.Services.AddSingleton<ISignalkClient>(Client);
            _ctx.Services.AddSingleton(api ?? Api);
            _ctx.Services.AddSingleton<IAppSettings>(Settings);
            _ctx.Services.AddSingleton<IToastService>(Toasts);
            Card = _ctx.Render<RouteAdvanceCard>();
        }

        public IHtmlSelectElement Select => (IHtmlSelectElement)Card.Find("select");
        public string Hint => Card.Find(".setting-hint").TextContent;

        public void ServerTells(string mode)
        {
            Client.Data.ApplyString(AutoAdvance, mode);
            Client.RaiseDataChanged();
        }

        public void Dispose() => _ctx.Dispose();
    }

    [Test]
    [Arguments(null, "is read when connected")]
    [Arguments("", "This server does not move routes on by itself")]
    public async Task WithoutTheServersSetting_ThisPlottersSwitchShows(string? told, string hint)
    {
        using var rig = new Rig(told);
        await Assert.That(rig.Hint).Contains(hint);

        rig.Card.Find("#auto-advance-switch").Change(false);

        await Assert.That(rig.Settings.AutoAdvanceWaypoints).IsFalse();
        await Assert.That(rig.Api.Sent).IsEmpty();
    }

    [Test]
    [Arguments("off", "Next WP")]
    [Arguments("arrivalCircle", "every plotter and the autopilot")]
    [Arguments("perpendicular", "every plotter and the autopilot")]
    [Arguments("either", "every plotter and the autopilot")]
    public async Task TheServersSetting_ShowsLive(string mode, string hint)
    {
        using var rig = new Rig("a mode of a later server");
        await Assert.That(rig.Card.FindAll("#auto-advance-switch")).IsEmpty();
        await Assert.That(rig.Select.Options.Select(o => o.TextContent)).IsEquivalentTo(
            ["Server: a mode of a later server", "Off", "Arrival circle", "Perpendicular", "Either (default)"]);
        await Assert.That(rig.Select.Value).IsEqualTo("a mode of a later server");

        // Set on another plotter.
        rig.ServerTells(mode);
        await Assert.That(rig.Select.Value).IsEqualTo(mode);
        await Assert.That(rig.Select.Options.Length).IsEqualTo(4);
        await Assert.That(rig.Hint).Contains(hint);
    }

    [Test]
    [Arguments("arrivalCircle", true)]
    [Arguments("either", false)]
    public async Task ACourseWithoutAnArrivalCircle_IsToldWhereTheRouteNeedsOne(string mode, bool told)
    {
        const string hint = "has no arrival circle";
        using var rig = new Rig(mode);
        await Assert.That(rig.Hint).DoesNotContain(hint);

        rig.Client.Data.ApplyCourseNextPointPosition(47.0, 8.0);
        rig.Client.Data.Apply("navigation.course.arrivalCircle", 0);
        rig.Client.RaiseDataChanged();
        await Assert.That(rig.Hint.Contains(hint)).IsEqualTo(told);

        rig.Client.Data.Apply("navigation.course.arrivalCircle", 100);
        rig.Client.RaiseDataChanged();
        await Assert.That(rig.Hint).DoesNotContain(hint);
    }

    [Test]
    public async Task WhileDisconnected_ItCannotBeChanged()
    {
        using var rig = new Rig("either");
        rig.Client.Disconnect();
        await Assert.That(rig.Select.IsDisabled).IsTrue();
        await Assert.That(rig.Hint).Contains("Reconnect to change");

        rig.Client.Connect();
        await Assert.That(rig.Select.IsDisabled).IsFalse();
    }

    [Test]
    public async Task AChange_GoesToTheServer_AndShowsBeforeTheStreamTells()
    {
        using var rig = new Rig("either");
        var change = rig.Select.ChangeAsync(new() { Value = "off" });
        await Assert.That(rig.Api.Sent).IsEquivalentTo([RouteAdvanceMode.Off]);
        await Assert.That((rig.Select.Value, rig.Select.IsDisabled)).IsEqualTo(("off", true));

        rig.Api.Answer.SetResult(ApiResult.Ok);
        await change;

        await Assert.That((rig.Select.Value, rig.Select.IsDisabled)).IsEqualTo(("off", false));
        await Assert.That(rig.Client.Data.ServerAutoAdvance?.Mode).IsEqualTo(RouteAdvanceMode.Off);
        await Assert.That(rig.Toasts.Shown).IsEmpty();
    }

    /// <summary>From the control down to the server's answer.</summary>
    [Test]
    [Arguments(HttpStatusCode.Unauthorized)]
    [Arguments(HttpStatusCode.Forbidden)]
    public async Task ALoginThatMayNotWrite_SeesTheServersValueAgain_AndWhy(HttpStatusCode refusal)
    {
        var http = ApiTestHelpers.MockClient(_ => new HttpResponseMessage(refusal)
        {
            Content = new StringContent("""{"state":"FAILED","statusCode":403,"message":"Unauthorised"}"""),
        });
        using var rig = new Rig("either",
            new CourseApi(http, ApiTestHelpers.FixedBaseUrl(), new FakeSettings(), NullLogger<CourseApi>.Instance));

        await rig.Select.ChangeAsync(new() { Value = "off" });

        await Assert.That((rig.Select.Value, rig.Select.IsDisabled)).IsEqualTo(("either", false));
        await Assert.That(rig.Toasts.Shown).IsEquivalentTo(
            [(ToastLevel.Error, "Route advance failed: it needs a login with write access on the server")]);
        await Assert.That(rig.Client.Data.ServerAutoAdvance?.Mode).IsEqualTo(RouteAdvanceMode.Either);
    }

    [Test]
    public async Task AnotherPlottersChangeMeanwhile_IsTheOneShown()
    {
        using var rig = new Rig("either");
        var change = rig.Select.ChangeAsync(new() { Value = "off" });
        rig.ServerTells("perpendicular");
        rig.Api.Answer.SetResult(ApiResult.Ok);
        await change;

        await Assert.That(rig.Select.Value).IsEqualTo("perpendicular");
    }
}
