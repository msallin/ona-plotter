using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary><see cref="UrlOrigin"/>: what a link state is kept per.</summary>
public class UrlOriginTests
{
    [Test]
    [Arguments("https://weather.example.com/{z}/{x}/{y}.png", "https://weather.example.com")]
    [Arguments("HTTPS://Weather.Example.COM:443/tiles/{z}", "https://weather.example.com")]
    [Arguments("http://signalk.local:80/charts/{z}/{x}/{y}.png", "http://signalk.local")]
    [Arguments("http://signalk.local:3000/charts/{z}/{x}/{y}.png", "http://signalk.local:3000")]
    [Arguments("https://host:8443?z={z}", "https://host:8443")]
    [Arguments("https://host#x", "https://host")]
    [Arguments("https://host", "https://host")]
    [Arguments("https://user:secret@host/x", "https://host")]
    [Arguments("https://{s}.tile.example.org/{z}/{x}/{y}.png", "https://{s}.tile.example.org")]
    [Arguments("//cdn.example.com/{z}/{x}/{y}.png", "//cdn.example.com")]
    [Arguments("/signalk/v2/api/resources/charts/{z}/{x}/{y}", "")]
    [Arguments("osm/{z}/{x}/{y}.png", "")]
    [Arguments("tiles/a://b/{z}", "")]
    [Arguments("", "")]
    [Arguments("https://weather.example.com./{z}", "https://weather.example.com")]
    [Arguments("http://signalk.local.:3000/x", "http://signalk.local:3000")]
    [Arguments("https://host:0443/x", "https://host")]
    [Arguments("http://host:00080/x", "http://host")]
    [Arguments("http://host:03000/x", "http://host:3000")]
    [Arguments("http://host:000/x", "http://host:0")]
    [Arguments("http://host:/x", "http://host")]
    [Arguments("http://[::1]:3000/x", "http://[::1]:3000")]
    [Arguments("http://[::1]/x", "http://[::1]")]
    [Arguments("http://[::0080]/x", "http://[::0080]")]
    [Arguments("https://[FE80::1]:443/x", "https://[fe80::1]")]
    [Arguments("https://host:{port}/x", "https://host:{port}")]
    [Arguments(" https://weather.example/{z}/{x}/{y}.png", "https://weather.example")]
    [Arguments("\t\n https://weather.example/{z}\r\n ", "https://weather.example")]
    [Arguments("\u0001https://h/x\u001f", "https://h")]
    [Arguments("ht\ttps://we\nather.exa\rmple/x", "https://weather.example")]
    [Arguments(" /signalk/charts/{z}/{x}/{y}.png", "")]
    [Arguments("https:\\\\host\\tiles\\{z}", "https://host")]
    [Arguments("https:/\\host:8443\\x", "https://host:8443")]
    [Arguments("https:host/x", "https://host")]
    [Arguments("\\\\cdn.example.com\\{z}", "//cdn.example.com")]
    [Arguments("\\tiles\\{z}", "")]
    [Arguments("foo://host\\path/x", "foo://host\\path")]
    [Arguments("blob:https://host.example/uuid", "https://host.example")]
    [Arguments("blob:HTTP://Host:80/uuid", "http://host")]
    [Arguments("blob:null/uuid", "blob:null")]
    [Arguments("blob:blob:https://host/uuid", "blob:blob:https://host")]
    [Arguments("ws://host:80/x", "ws://host")]
    [Arguments("wss://host:0443/x", "wss://host")]
    [Arguments("ftp://host:21/x", "ftp://host")]
    [Arguments("ws://host:443/x", "ws://host:443")]
    [Arguments("{scheme}://host.example/{z}/{x}/{y}.png", "{scheme}://host.example")]
    [Arguments("{base}/tiles/{z}", "{base}")]
    [Arguments("{s}.tile.example.org/{z}", "{s}.tile.example.org")]
    [Arguments("localhost:3000/tiles/{z}", "localhost:3000")]
    [Arguments("data:image/png;base64,AAAA", "data:image")]
    [Arguments("//host:443/x", "//host:443")]
    [Arguments("//host:/x", "//host")]
    [Arguments("https://host../x", "https://host")]
    [Arguments("./tiles/{z}", "")]
    [Arguments("?tile={z}", "")]
    [Arguments("#{z}", "")]
    [Arguments("2x/{z}/{x}/{y}.png", "")]
    [Arguments("https://", "https://")]
    [Arguments("{base}", "{base}")]
    [Arguments("//", "//")]
    [Arguments("https://host ", "https://host")]
    [Arguments(" https://ho\tst ", "https://host")]
    [Arguments(".tiles:{z}", "")]
    [Arguments("{s}://host/x?u=http://other", "{s}://host")]
    [Arguments("://host/x", "://host")]
    [Arguments("{base}:///tiles", "{base}://")]
    [Arguments("https://?q", "https://")]
    [Arguments("https://@host/x", "https://host")]
    [Arguments("http://:80/x", "http://")]
    public async Task Of_IsSchemeHostAndPort(string template, string origin)
    {
        await Assert.That(UrlOrigin.Of(template)).IsEqualTo(origin);
    }

    [Test]
    public async Task Of_KeepsADifferentPortApart_AndANonDefaultPortOfTheOtherScheme()
    {
        await Assert.That(UrlOrigin.Of("http://h:3000/a")).IsNotEqualTo(UrlOrigin.Of("http://h:3001/a"));
        await Assert.That(UrlOrigin.Of("http://h:443/a")).IsEqualTo("http://h:443");
        await Assert.That(UrlOrigin.Of("https://h:80/a")).IsEqualTo("https://h:80");
        await Assert.That(UrlOrigin.Of("http://h/a")).IsNotEqualTo(UrlOrigin.Of("https://h/a"));
    }

    [Test]
    public async Task Of_KeepsTheSpellingsItCannotFold_Apart()
    {
        // Documented: a {s} placeholder is not its literal subdomains, and a
        // protocol-relative template is not the page's scheme.
        await Assert.That(UrlOrigin.Of("https://{s}.tile.example.org/{z}")).IsNotEqualTo(UrlOrigin.Of("https://a.tile.example.org/{z}"));
        await Assert.That(UrlOrigin.Of("//host/{z}")).IsNotEqualTo(UrlOrigin.Of("https://host/{z}"));
    }
}
