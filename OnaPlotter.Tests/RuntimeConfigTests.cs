using System.Text.Json;
using Microsoft.Extensions.Logging;
using OnaPlotter.Server;

namespace OnaPlotter.Tests;

/// <summary>What the Docker host writes into the published app from
/// SK_SERVER_URL and BASE_HREF.</summary>
public class RuntimeConfigTests
{
    [Test]
    [Arguments("http://boat:3000", "http://boat:3000")]
    [Arguments(" http://boat:3000\r\n", "http://boat:3000")]
    [Arguments("http://boat/\"a\\b", "http://boat/\"a\\b")]
    [Arguments("http://boat/a\nb\tc", "http://boat/a\nb\tc")]
    public async Task AppSettings_NameTheServer_WhateverTheVariableHolds(string variable, string expected)
    {
        using var json = JsonDocument.Parse(RuntimeConfig.AppSettingsJson(variable));

        var url = json.RootElement.GetProperty("SignalK").GetProperty("ServerUrl").GetString();

        await Assert.That(url).IsEqualTo(expected);
    }

    [Test]
    [Arguments("onaplotter", "/onaplotter/")]
    [Arguments("/onaplotter", "/onaplotter/")]
    [Arguments("onaplotter/", "/onaplotter/")]
    [Arguments(" /a/b/\n", "/a/b/")]
    [Arguments("/", "/")]
    public async Task BaseHref_HasASlashAtBothEnds(string variable, string expected)
    {
        await Assert.That(RuntimeConfig.NormalizeBaseHref(variable)).IsEqualTo(expected);
    }

    [Test]
    public async Task Patch_ReplacesTheBaseTagsValueOnly()
    {
        var patched = RuntimeConfig.PatchBaseHref(
            "<head><base href=\"/\" /><link href=\"css/app.css\" /></head>", "/onaplotter/");

        await Assert.That(patched)
            .IsEqualTo("<head><base href=\"/onaplotter/\" /><link href=\"css/app.css\" /></head>");
    }

    [Test]
    public async Task Patch_KeepsTheValueInsideItsAttribute()
    {
        var patched = RuntimeConfig.PatchBaseHref("<base href=\"/\" />", "/\"><script>&/");

        await Assert.That(patched).IsEqualTo("<base href=\"/&quot;&gt;&lt;script&gt;&amp;/\" />");
    }

    [Test]
    [Arguments("<head></head>")]
    [Arguments("<head><base href=\"/")]
    public async Task Patch_RefusesAPageWithoutAWholeBaseTag(string html)
    {
        await Assert.That(RuntimeConfig.PatchBaseHref(html, "/x/")).IsNull();
    }

    /// <summary>The published files, in a directory of the test's own.</summary>
    private sealed class WebRoot : IDisposable
    {
        public const string PublishedSettings = "{ \"SignalK\": { \"ServerUrl\": \"http://localhost:3000\" } }";
        public const string PublishedIndex = "<head><base href=\"/published/\" /></head>";

        public WebRoot(string? index = PublishedIndex)
        {
            File.WriteAllText(Settings, PublishedSettings);
            if (index is not null) File.WriteAllText(Index, index);
        }

        public string Path { get; } = Directory.CreateTempSubdirectory("ona-webroot-").FullName;
        public string Settings => System.IO.Path.Combine(Path, "appsettings.json");
        public string Index => System.IO.Path.Combine(Path, "index.html");
        public RecordingLogger<WebRoot> Log { get; } = new();
        public int Warnings => Log.Entries.Count(e => e.Level == LogLevel.Warning);

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    [Test]
    [Arguments(null, null, WebRoot.PublishedSettings, WebRoot.PublishedIndex)]
    [Arguments(" ", "\n", WebRoot.PublishedSettings, WebRoot.PublishedIndex)]
    [Arguments("http://boat:3000", " ",
        "{ \"SignalK\": { \"ServerUrl\": \"http://boat:3000\" } }\n", WebRoot.PublishedIndex)]
    [Arguments(" ", "ona", WebRoot.PublishedSettings, "<head><base href=\"/ona/\" /></head>")]
    public async Task Apply_WritesWhatIsSet_AndLeavesTheRestAsPublished(
        string? serverUrl, string? baseHref, string settings, string index)
    {
        using var root = new WebRoot();

        RuntimeConfig.Apply(serverUrl, baseHref, root.Path, root.Log);

        await Assert.That(File.ReadAllText(root.Settings)).IsEqualTo(settings);
        await Assert.That(File.ReadAllText(root.Index)).IsEqualTo(index);
        await Assert.That(root.Warnings).IsEqualTo(0);
    }

    [Test]
    public async Task Apply_WithoutAWebRoot_WarnsAndWritesNothing()
    {
        using var root = new WebRoot();
        var missing = Path.Combine(root.Path, "wwwroot");

        RuntimeConfig.Apply("http://boat:3000", "ona", missing, root.Log);

        await Assert.That(Directory.Exists(missing)).IsFalse();
        await Assert.That(root.Warnings).IsEqualTo(1);
    }

    [Test]
    [Arguments(null)]
    [Arguments("<head></head>")]
    public async Task Apply_ThatCannotSetTheBase_WarnsAndLeavesTheIndexAlone(string? index)
    {
        using var root = new WebRoot(index);

        RuntimeConfig.Apply(null, "ona", root.Path, root.Log);

        await Assert.That(File.Exists(root.Index) ? File.ReadAllText(root.Index) : null).IsEqualTo(index);
        await Assert.That(root.Warnings).IsEqualTo(1);
    }
}
