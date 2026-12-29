using System.Text.Json;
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
}
