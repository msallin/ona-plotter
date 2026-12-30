using System.Net;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>What <see cref="UpdateChecker"/> asks, on a client without a base
/// address like the app's, and what it makes of the answer.</summary>
public class UpdateCheckerTests
{
    private const string Page = "http://boat.local:3000/signalk-onaplotter/", Running = "abc1234";

    private static UpdateChecker Checker(Func<HttpRequestMessage, HttpResponseMessage> host, string page = Page,
        string running = Running, FakeTimeProvider? time = null) =>
        new(ApiTestHelpers.MockClient(host), new FakeNav(page, page + "settings"), time ?? TestClock.New(), running);

    private static HttpResponseMessage Answer(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body) };

    private static HttpResponseMessage Build(string hash) =>
        Answer($"window.OnaPlotterBuild = {{ hash: \"{hash}\", utc: \"2026-04-24 12:34\" }};");

    [Test]
    [Arguments(Page)]
    [Arguments("http://localhost:5282/")]
    public async Task It_Asks_The_Host_Of_The_Page_Under_Its_Mount_Path(string page)
    {
        var asked = new List<string>();
        using var checker = Checker(request =>
        {
            asked.Add(request.RequestUri!.AbsoluteUri);
            return Build("other99");
        }, page);

        await checker.CheckAsync();

        await Assert.That(asked).IsEquivalentTo(new[] { $"{page}js/version.g.js?_={TestClock.FixedUtcNow.Ticks}" });
    }

    [Test]
    public async Task Another_Build_On_The_Host_Is_An_Update_And_Stays_One()
    {
        string hash = Running;
        using var checker = Checker(_ => Build(hash));
        int changes = 0;
        checker.OnChanged += () => changes++;

        await checker.CheckAsync();
        await Assert.That(checker.IsUpdateAvailable).IsFalse();
        await Assert.That(checker.HostBuild).IsNull();

        hash = "other99";
        await checker.CheckAsync();
        await checker.CheckAsync();
        await Assert.That(checker.IsUpdateAvailable).IsTrue();
        await Assert.That(checker.HostBuild).IsEqualTo("other99");
        await Assert.That(changes).IsEqualTo(2);

        // One of several hosts still has the old build: nothing to fetch there.
        hash = Running;
        await checker.CheckAsync();
        await Assert.That(checker.IsUpdateAvailable).IsTrue();
        await Assert.That(checker.HostBuild).IsNull();
    }

    // The service worker's update state is re-checked on this cadence
    // (AppUpdateService.PollAsync), so a check without an answer counts too.
    [Test]
    [Arguments("offline")]
    [Arguments("timeout")]
    [Arguments("missing")]
    [Arguments("another page")]
    public async Task No_Usable_Answer_Is_No_Update_But_A_Check(string answer)
    {
        using var checker = Checker(_ => answer switch
        {
            "offline" => throw new HttpRequestException("offline"),
            "timeout" => throw new TaskCanceledException(),
            "missing" => Answer("", HttpStatusCode.NotFound),
            _ => Answer("<html>Sign in to the marina's network</html>"),
        });
        int checks = 0;
        checker.OnChecked += () => checks++;

        await checker.CheckAsync();
        await checker.CheckAsync();

        await Assert.That(checks).IsEqualTo(2);
        await Assert.That(checker.IsUpdateAvailable).IsFalse();
        await Assert.That(checker.LatestHash).IsNull();
    }

    [Test]
    public async Task A_Build_Made_Without_Git_Is_Never_Compared()
    {
        using var checker = Checker(_ => Build("other99"), running: "unknown");

        await checker.CheckAsync();

        await Assert.That(checker.LatestHash).IsEqualTo("other99");
        await Assert.That(checker.IsUpdateAvailable).IsFalse();
    }

    [Test]
    public async Task It_Checks_Soon_After_The_Start_And_Then_Now_And_Again_Until_It_Is_Stopped()
    {
        var time = TestClock.New();
        int asked = 0;
        using var checker = Checker(_ =>
        {
            asked++;
            return Build(Running);
        }, time: time);
        await checker.StartAsync(default);

        time.Advance(TimeSpan.FromSeconds(UpdateChecker.FirstCheckSeconds - 1));
        await Assert.That(asked).IsEqualTo(0);
        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(asked).IsEqualTo(1);
        time.Advance(TimeSpan.FromMinutes(UpdateChecker.CheckIntervalMinutes));
        await Assert.That(asked).IsEqualTo(2);

        await checker.StopAsync(default);
        time.Advance(TimeSpan.FromHours(1));
        await Assert.That(asked).IsEqualTo(2);
    }
}
