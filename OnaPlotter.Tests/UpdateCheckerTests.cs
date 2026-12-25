using System.Net;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>What <see cref="UpdateChecker"/> asks, on a client without a base
/// address like the app's, and what it makes of the answer.</summary>
public class UpdateCheckerTests
{
    private const string Page = "http://boat.local:3000/signalk-onaplotter/", Running = "abc1234";

    private static UpdateChecker Checker(Func<HttpRequestMessage, HttpResponseMessage> host, string page = Page) =>
        new(ApiTestHelpers.MockClient(host), new FakeNav(page, page + "settings"), new FakeTimeProvider(TestClock.FixedUtcNow), Running);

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
}
