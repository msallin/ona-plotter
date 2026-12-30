using Microsoft.Extensions.Configuration;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the three URL-construction responsibilities of SignalKBaseUrl:
/// pick the configured server (or fall back to the page origin), strip
/// path+query to scheme://host:port, and derive ws/wss for the stream.
/// </summary>
public class SignalKBaseUrlTests
{
    private static IConfiguration Config(string? serverUrl)
    {
        var dict = new Dictionary<string, string?>();
        if (serverUrl is not null) dict["SignalK:ServerUrl"] = serverUrl;
        return new ConfigurationBuilder().AddInMemoryCollection(dict!).Build();
    }

    /// <summary>The resolver of a page at <paramref name="page"/>, without a
    /// configured server.</summary>
    internal static SignalKBaseUrl OnPage(string page, IAppSettings settings) =>
        new(Config("auto"), new FakeNav(page), settings);

    [Test]
    [Arguments("https://boat.local:3000/anything", "http://ignored.local/", "http://ignored.local/page", "https://boat.local:3000")]
    // "auto": installed as a Signal K webapp
    [Arguments("auto", "https://openplotter.local/signalk-onaplotter/", "https://openplotter.local/signalk-onaplotter/map", "https://openplotter.local:443")]
    public async Task The_Configured_Url_Or_The_Page_Origin(
        string configured, string baseUri, string pageUri, string expected)
    {
        var bu = new SignalKBaseUrl(Config(configured),
            new FakeNav(baseUri, pageUri), new FakeSettings());

        await Assert.That(bu.BaseUrl).IsEqualTo(expected);
    }

    [Test]
    public async Task Empty_Or_Missing_Config_Falls_Back_To_Page_Origin()
    {
        var bu = new SignalKBaseUrl(Config(null),
            new FakeNav("http://localhost:5282/", "http://localhost:5282/map"), new FakeSettings());
        await Assert.That(bu.BaseUrl).IsEqualTo("http://localhost:5282");

        var bu2 = new SignalKBaseUrl(Config(""),
            new FakeNav("http://localhost:5282/", "http://localhost:5282/map"), new FakeSettings());
        await Assert.That(bu2.BaseUrl).IsEqualTo("http://localhost:5282");
    }

    [Test]
    public async Task Combine_Joins_Path_To_BaseUrl()
    {
        var bu = new SignalKBaseUrl(Config("http://boat.local:3000"),
            new FakeNav("http://x/", "http://x/"), new FakeSettings());
        await Assert.That(bu.Combine("/signalk/v1/api/vessels"))
            .IsEqualTo("http://boat.local:3000/signalk/v1/api/vessels");
    }

    [Test]
    public async Task StreamUri_Derives_Ws_From_Http()
    {
        var bu = new SignalKBaseUrl(Config("http://boat.local:3000"),
            new FakeNav("http://x/", "http://x/"), new FakeSettings());
        var stream = bu.StreamUri();
        await Assert.That(stream.Scheme).IsEqualTo("ws");
        await Assert.That(stream.Host).IsEqualTo("boat.local");
        await Assert.That(stream.Port).IsEqualTo(3000);
        await Assert.That(stream.AbsolutePath).IsEqualTo("/signalk/v1/stream");
    }

    [Test]
    public async Task StreamUri_Derives_Wss_From_Https()
    {
        var bu = new SignalKBaseUrl(Config("https://openplotter.local"),
            new FakeNav("http://x/", "http://x/"), new FakeSettings());
        var stream = bu.StreamUri();
        await Assert.That(stream.Scheme).IsEqualTo("wss");
    }

    [Test]
    public async Task StreamUri_Subscribes_To_Nothing()
    {
        // "subscribe=none" keeps the firehose off at connect; the client
        // sends explicit subscriptions after the socket is up.
        var bu = new SignalKBaseUrl(Config("http://boat.local:3000"),
            new FakeNav("http://x/", "http://x/"), new FakeSettings());
        var stream = bu.StreamUri();
        await Assert.That(stream.Query).IsEqualTo("?subscribe=none");
    }

    [Test]
    [Arguments(false, "http://other.local:8080")] // the flag decides, not the URL
    [Arguments(true, "")] // must not brick the app
    public async Task Standalone_Off_Or_Without_A_Url_Uses_The_Fallback_Origin(bool standalone, string standaloneUrl)
    {
        var settings = new FakeSettings
        {
            StandaloneMode = standalone,
            StandaloneServerUrl = standaloneUrl,
        };
        var bu = new SignalKBaseUrl(Config("http://boat.local:3000"),
            new FakeNav("http://x/", "http://x/"), settings);
        await Assert.That(bu.BaseUrl).IsEqualTo("http://boat.local:3000");
    }

    [Test]
    public async Task Standalone_Mode_On_With_Valid_Url_Routes_Through_It()
    {
        var settings = new FakeSettings
        {
            StandaloneMode = true,
            StandaloneServerUrl = "https://remote.example.com:8443",
        };
        var bu = new SignalKBaseUrl(Config("http://boat.local:3000"),
            new FakeNav("http://x/", "http://x/"), settings);
        await Assert.That(bu.BaseUrl).IsEqualTo("https://remote.example.com:8443");

        // REST + WS both pick up the standalone URL (regression: before
        // the resolver routed through settings, Combine and StreamUri
        // captured the fallback at construction).
        await Assert.That(bu.Combine("/signalk/v1/api/vessels"))
            .IsEqualTo("https://remote.example.com:8443/signalk/v1/api/vessels");
        var stream = bu.StreamUri();
        await Assert.That(stream.Scheme).IsEqualTo("wss");
        await Assert.That(stream.Host).IsEqualTo("remote.example.com");
        await Assert.That(stream.Port).IsEqualTo(8443);
    }

    [Test]
    public async Task BaseUrl_Changed_Event_Fires_On_Url_Flip()
    {
        var settings = new FakeSettings
        {
            StandaloneMode = false,
            StandaloneServerUrl = "https://remote.example.com:8443",
        };
        var bu = new SignalKBaseUrl(Config("http://boat.local:3000"),
            new FakeNav("http://x/", "http://x/"), settings);
        int fired = 0;
        bu.OnBaseUrlChanged += () => fired++;

        // Flip the flag - the resolved origin should now change. The
        // SignalKBaseUrl resolver listens to OnSettingsChanged on the
        // settings instance; FakeSettings does not auto-fire from its
        // mutable properties, so drive the wire by calling Set...Async
        // (which DOES invoke OnSettingsChanged on the production
        // service) - but our Fake doesn't fire either. Drive the
        // event directly via the InvokeOnSettingsChanged hook.
        settings.StandaloneMode = true;
        settings.InvokeOnSettingsChanged();
        await Assert.That(fired).IsEqualTo(1);
        await Assert.That(bu.BaseUrl).IsEqualTo("https://remote.example.com:8443");

        // Idempotent: a settings-changed fan-out that doesn't move the
        // resolved URL must NOT re-fire the event.
        settings.InvokeOnSettingsChanged();
        await Assert.That(fired).IsEqualTo(1);
    }

    [Test]
    public async Task The_Url_Changes_Also_With_Nobody_Listening()
    {
        var settings = new FakeSettings();
        var url = OnPage("http://boat.local:3000/", settings);

        settings.StandaloneMode = true;
        settings.StandaloneServerUrl = "http://other.local:3000";
        settings.InvokeOnSettingsChanged();

        await Assert.That(url.BaseUrl).IsEqualTo("http://other.local:3000");
    }
}
