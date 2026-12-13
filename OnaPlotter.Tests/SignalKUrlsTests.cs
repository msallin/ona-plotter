using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

public class SignalKUrlsTests
{
    [Test]
    public async Task Route_UrlEncodesId()
    {
        // Weird IDs with slashes or spaces shouldn't break the URL.
        var url = SignalKUrls.Route("abc/xyz id");
        await Assert.That(url).IsEqualTo("/signalk/v2/api/resources/routes/abc%2Fxyz%20id");
    }

    [Test]
    public async Task Waypoint_UrlEncodesId()
    {
        var url = SignalKUrls.Waypoint("uuid-1234");
        await Assert.That(url).IsEqualTo("/signalk/v2/api/resources/waypoints/uuid-1234");
    }

    [Test]
    public async Task StreamWs_Http_ToWs()
    {
        var uri = SignalKUrls.StreamWs("http://example.local:3000");
        await Assert.That(uri.ToString())
            .IsEqualTo("ws://example.local:3000/signalk/v1/stream?subscribe=none");
    }

    [Test]
    public async Task StreamWs_Https_ToWss()
    {
        // Uri.ToString() strips the default wss port 443.
        var uri = SignalKUrls.StreamWs("https://example.com:443", "self");
        await Assert.That(uri.Scheme).IsEqualTo("wss");
        await Assert.That(uri.Host).IsEqualTo("example.com");
        await Assert.That(uri.PathAndQuery).IsEqualTo("/signalk/v1/stream?subscribe=self");
    }

    [Test]
    public async Task ExtractRouteId_FullPath()
    {
        var id = SignalKUrls.ExtractRouteId("/resources/routes/abc-123");
        await Assert.That(id).IsEqualTo("abc-123");
    }

    [Test]
    public async Task ExtractRouteId_SignalKPath()
    {
        var id = SignalKUrls.ExtractRouteId("/signalk/v2/api/resources/routes/uuid");
        await Assert.That(id).IsEqualTo("uuid");
    }

    [Test]
    public async Task ExtractRouteId_BareId_Unchanged()
    {
        var id = SignalKUrls.ExtractRouteId("just-the-id");
        await Assert.That(id).IsEqualTo("just-the-id");
    }

    [Test]
    public async Task ExtractRouteId_StripsTrailingSlash()
    {
        // Some SK servers emit a trailing slash on the resource href.
        // Without canonicalisation, id-equality compares fail
        // ("uuid" != "uuid/") so JumpToRouteWaypoint silently no-ops.
        var id = SignalKUrls.ExtractRouteId("/resources/routes/uuid/");
        await Assert.That(id).IsEqualTo("uuid");
    }

    [Test]
    public async Task ExtractRouteId_StripsQueryString()
    {
        // Custom plugins occasionally append "?context=vessels.self"
        // or "?expand=metadata"; the id is everything before the "?".
        var id = SignalKUrls.ExtractRouteId("/resources/routes/uuid?expand=metadata");
        await Assert.That(id).IsEqualTo("uuid");
    }

    [Test]
    public async Task ExtractRouteId_StripsFragment()
    {
        // Fragments from a URL the helm pasted into a config file or
        // the address bar shouldn't break id matching.
        var id = SignalKUrls.ExtractRouteId("/resources/routes/uuid#wp-3");
        await Assert.That(id).IsEqualTo("uuid");
    }

    [Test]
    public async Task ExtractRouteId_StripsAllSuffixesCombined()
    {
        // Stress: fragment + query + trailing slash. Fragment takes
        // precedence over query (URL grammar), so "?" inside the
        // fragment must not be re-interpreted as a query.
        var id = SignalKUrls.ExtractRouteId("/resources/routes/uuid/?a=1#frag?why=q");
        await Assert.That(id).IsEqualTo("uuid");
    }

    [Test]
    public async Task ExtractRouteId_EmptyString_Unchanged()
    {
        // Defensive: don't crash on an empty href (caller fed null /
        // empty due to a stale state - the routing layer fails
        // gracefully on a missing id).
        var id = SignalKUrls.ExtractRouteId("");
        await Assert.That(id).IsEqualTo("");
    }

    [Test]
    public async Task RadarSpokeWs_Http_ToWs_PreservesPort()
    {
        // Radar API 3.4.0 reaches the spoke WebSocket by convention
        // only (the radar list carries no URL), and signalk-server
        // upgrades exactly /radars/{id}/spokes: any other path opens a
        // socket that never sends a spoke. Pin the exact path.
        var uri = SignalKUrls.RadarSpokeWs("http://openplotter.local:3000", "nav0231A");
        await Assert.That(uri.ToString())
            .IsEqualTo("ws://openplotter.local:3000/signalk/v2/api/vessels/self/radars/nav0231A/spokes");
    }

    [Test]
    public async Task RadarSpokeWs_Https_ToWss()
    {
        // wss derives from https; .Uri normalises 443 out of ToString().
        var uri = SignalKUrls.RadarSpokeWs("https://openplotter.local:443", "r");
        await Assert.That(uri.Scheme).IsEqualTo("wss");
        await Assert.That(uri.Host).IsEqualTo("openplotter.local");
        await Assert.That(uri.AbsolutePath).IsEqualTo("/signalk/v2/api/vessels/self/radars/r/spokes");
    }

    [Test]
    public async Task RadarSpokeWs_EscapesRadarId()
    {
        // Radar ids in the wild are alphanum (Mayara emits "nav0231A"),
        // but the spec doesn't forbid weirder shapes. A slash-bearing
        // id must escape, otherwise it'd path-traverse out of /radars/.
        var uri = SignalKUrls.RadarSpokeWs("http://h:80", "a/b");
        await Assert.That(uri.AbsolutePath).IsEqualTo("/signalk/v2/api/vessels/self/radars/a%2Fb/spokes");
    }

    [Test]
    public async Task RadarSpokeWs_WithToken_AppendsEscapedTokenQuery()
    {
        // signalk-server authenticates the spoke socket's upgrade from
        // ?token=; a browser WebSocket can carry no header. JWTs are
        // URL-safe, but the escape keeps any other token intact.
        var uri = SignalKUrls.RadarSpokeWs("https://boat.local:443", "nav0231A", "ab+c/d=");
        await Assert.That(uri.AbsoluteUri)
            .IsEqualTo("wss://boat.local/signalk/v2/api/vessels/self/radars/nav0231A/spokes?token=ab%2Bc%2Fd%3D");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    public async Task RadarSpokeWs_WithoutToken_HasNoQuery(string? token)
    {
        var uri = SignalKUrls.RadarSpokeWs("http://openplotter.local:3000", "nav0231A", token);
        await Assert.That(uri.Query).IsEqualTo("");
    }

    [Test]
    public async Task AppendToken_ProviderUrlWithQuery_AddsTokenAsAnotherParameter()
    {
        // A provider-supplied same-origin spokeDataUrl may already carry
        // a query; the token joins it rather than replacing it.
        var uri = SignalKUrls.AppendToken(new Uri("wss://boat.local/radar/spokes?id=nav1"), "eyJ.x.y");
        await Assert.That(uri.AbsoluteUri).IsEqualTo("wss://boat.local/radar/spokes?id=nav1&token=eyJ.x.y");
    }

    [Test]
    public async Task AppendToken_NoToken_ReturnsSameUri()
    {
        var original = new Uri("wss://boat.local:443/radar/spokes");
        await Assert.That(ReferenceEquals(SignalKUrls.AppendToken(original, null), original)).IsTrue();
        await Assert.That(ReferenceEquals(SignalKUrls.AppendToken(original, ""), original)).IsTrue();
    }

    [Test]
    public async Task RadarState_BuildsStatePath_EscapingId()
    {
        // Live status + control values (Radar API 3.4.0). A slash-
        // bearing id must stay inside its /radars/{id} segment.
        await Assert.That(SignalKUrls.RadarState("nav0231A"))
            .IsEqualTo("/signalk/v2/api/vessels/self/radars/nav0231A/state");
        await Assert.That(SignalKUrls.RadarState("a/b"))
            .IsEqualTo("/signalk/v2/api/vessels/self/radars/a%2Fb/state");
    }

    [Test]
    public async Task IsSpokeUrlOnSameOrigin_Matching()
    {
        // The browser would happily open whatever URL the server
        // hands us; a same-origin guard is the only thing standing
        // between a hostile plugin and SSRF / exfil. Pin the
        // expected matrix.
        await Assert.That(SignalKUrls.IsSpokeUrlOnSameOrigin(
            "ws://h.local:3000/signalk/v2/api/vessels/self/radars/r/spokes",
            "http://h.local:3000")).IsTrue();
        await Assert.That(SignalKUrls.IsSpokeUrlOnSameOrigin(
            "wss://h.local:443/signalk/v2/api/vessels/self/radars/r/spokes",
            "https://h.local:443")).IsTrue();
    }

    [Test]
    public async Task IsSpokeUrlOnSameOrigin_RejectsCrossOrigin()
    {
        // Different host - exfiltration vector.
        await Assert.That(SignalKUrls.IsSpokeUrlOnSameOrigin(
            "wss://attacker.example.com/signalk/v2/api/vessels/self/radars/r/spokes",
            "https://h.local:443")).IsFalse();
        // Different port - LAN pivot vector.
        await Assert.That(SignalKUrls.IsSpokeUrlOnSameOrigin(
            "ws://h.local:8080/signalk/v2/api/vessels/self/radars/r/spokes",
            "http://h.local:3000")).IsFalse();
    }

    [Test]
    public async Task IsSpokeUrlOnSameOrigin_RejectsNonWsScheme()
    {
        // http(s):// might be a way to coerce the browser into
        // dispatching cookies on a non-WebSocket request. ws / wss
        // only.
        await Assert.That(SignalKUrls.IsSpokeUrlOnSameOrigin(
            "http://h.local:3000/signalk/v2/api/vessels/self/radars/r/spokes",
            "http://h.local:3000")).IsFalse();
        await Assert.That(SignalKUrls.IsSpokeUrlOnSameOrigin(
            "javascript:alert(1)",
            "http://h.local:3000")).IsFalse();
        await Assert.That(SignalKUrls.IsSpokeUrlOnSameOrigin(
            "file:///etc/passwd",
            "http://h.local:3000")).IsFalse();
    }

    [Test]
    public async Task IsSpokeUrlOnSameOrigin_RejectsSchemeMismatch()
    {
        // ws against an https origin should be rejected - the
        // helm's TLS posture must transit to wss.
        await Assert.That(SignalKUrls.IsSpokeUrlOnSameOrigin(
            "ws://h.local:443/signalk/v2/api/vessels/self/radars/r/spokes",
            "https://h.local:443")).IsFalse();
    }

    [Test]
    public async Task IsSpokeUrlOnSameOrigin_NullEmptyMalformed()
    {
        await Assert.That(SignalKUrls.IsSpokeUrlOnSameOrigin(null!, "http://h.local:3000")).IsFalse();
        await Assert.That(SignalKUrls.IsSpokeUrlOnSameOrigin("", "http://h.local:3000")).IsFalse();
        await Assert.That(SignalKUrls.IsSpokeUrlOnSameOrigin("not a url", "http://h.local:3000")).IsFalse();
    }

    [Test]
    public async Task WeatherPaths_ArePinned()
    {
        await Assert.That(SignalKUrls.WeatherPointForecast(47.123456, -8.5, 36))
            .IsEqualTo("/signalk/v2/api/weather/forecasts/point?lat=47.12346&lon=-8.50000&count=36");
        await Assert.That(SignalKUrls.WeatherWarnings(-33.9, 151.25))
            .IsEqualTo("/signalk/v2/api/weather/warnings?lat=-33.90000&lon=151.25000");
    }

    [Test]
    public async Task WeatherPaths_UseInvariantDecimalSeparator()
    {
        // A comma-decimal locale must not reach the query string: the
        // server parses "47,1" as NaN and answers "Invalid position data!".
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            await Assert.That(SignalKUrls.WeatherWarnings(47.1, 8.2))
                .IsEqualTo("/signalk/v2/api/weather/warnings?lat=47.10000&lon=8.20000");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = saved;
        }
    }
}
