using System.Net;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="AuthApi"/>'s contract with
/// <c>/skServer/loginStatus</c>: parses the documented JSON shape,
/// surfaces null on absent endpoint / transport failure, and the
/// derived <see cref="LoginStatus.ShouldShowLoginWarning"/> rule
/// matches helm intent (warn only when SK has security enabled and
/// the session can't write).
/// </summary>
public class AuthApiTests
{
    private static AuthApi Api(string body, HttpStatusCode status = HttpStatusCode.OK,
        Action<HttpRequestMessage>? onRequest = null)
    {
        var http = ApiTestHelpers.MockClient(req =>
        {
            onRequest?.Invoke(req);
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path.Contains("/skServer/loginStatus", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        return new AuthApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<AuthApi>.Instance);
    }

    [Test]
    public async Task NotLoggedIn_Body_Parses_AndFlagsTriggerBanner()
    {
        // The exact response openplotter.local returned during
        // implementation - pin so a future SK-server tweak that
        // renames a field surfaces as a parser break.
        string body = """
        {"status":"notLoggedIn","readOnlyAccess":true,"authenticationRequired":true,"allowNewUserRegistration":false,"allowDeviceAccessRequests":true,"securityWasEnabled":false}
        """;
        var s = await Api(body).GetLoginStatusAsync();

        await Assert.That(s).IsNotNull();
        await Assert.That(s!.Status).IsEqualTo("notLoggedIn");
        await Assert.That(s.AuthenticationRequired).IsTrue();
        await Assert.That(s.ShouldShowLoginWarning).IsTrue();
    }

    // The password belongs to that server, whatever the current one is.
    [Test]
    public async Task Login_Goes_To_The_Server_The_Caller_Names()
    {
        Uri? asked = null;
        await Api("", onRequest: req => asked = req.RequestUri).LoginAsync("http://boat.local:3000", "ona", "pwd");

        await Assert.That(asked!.AbsoluteUri).IsEqualTo("http://boat.local:3000/signalk/v1/auth/login");
    }

    [Test]
    public async Task Login_Sends_The_Credentials_As_Json_Without_A_Charset()
    {
        // signalk-server compares the content type strictly.
        (string? Type, string Body) sent = default;
        await Api("", onRequest: req => sent = (req.Content!.Headers.ContentType?.ToString(),
            req.Content.ReadAsStringAsync().Result)).LoginAsync(ApiTestHelpers.TestBase, "ona", "p\"w");

        await Assert.That(sent.Body).IsEqualTo("""{"username":"ona","password":"p\u0022w"}""");
        await Assert.That(sent.Type).IsEqualTo("application/json");
    }

    [Test]
    public async Task LoginStatus_Probe_Bypasses_The_Browser_Http_Cache()
    {
        // Auth state comes from the network: a cached answer offline
        // would report the last login instead of "unknown".
        HttpRequestMessage? seen = null;
        await Api("""{"status":"loggedIn"}""", onRequest: req => seen = req).GetLoginStatusAsync();

        var key = new HttpRequestOptionsKey<IDictionary<string, object>>("WebAssemblyFetchOptions");
        await Assert.That(seen).IsNotNull();
        await Assert.That(seen!.Options.TryGetValue(key, out var fetchOptions)).IsTrue();
        await Assert.That(fetchOptions!["cache"]).IsEqualTo("no-store");
    }

    [Test]
    public async Task LoggedIn_Hides_Banner()
    {
        // Logged-in session: status flips, readOnlyAccess goes false,
        // username carries through. Banner stays hidden.
        string body = """
        {"status":"loggedIn","username":"helm","readOnlyAccess":false,"authenticationRequired":true}
        """;
        var s = await Api(body).GetLoginStatusAsync();

        await Assert.That(s).IsNotNull();
        await Assert.That(s!.Username).IsEqualTo("helm");
        await Assert.That(s.ShouldShowLoginWarning).IsFalse();
    }

    [Test]
    public async Task LoggedIn_Admin_With_ReadOnlyAccess_Hides_Banner()
    {
        // Field-captured response from openplotter.local for a logged-in
        // admin: status=loggedIn, BUT readOnlyAccess=true. Treating
        // readOnlyAccess as a per-user authority would light the chip
        // on a fully-logged-in admin ("I am logged in but the chip
        // says I'm not"). Trust status=="loggedIn" alone;
        // readOnlyAccess is a server-config
        // signal ("by default sessions are read-only") that even a
        // signed-in admin sees as true. Pinned here so a future rule
        // tweak that re-introduces readOnlyAccess into the gate goes
        // red against this exact body.
        string body = """
        {"status":"loggedIn","readOnlyAccess":true,"authenticationRequired":true,"allowNewUserRegistration":false,"allowDeviceAccessRequests":true,"userLevel":"admin","username":"ona","securityWasEnabled":false}
        """;
        var s = await Api(body).GetLoginStatusAsync();

        await Assert.That(s).IsNotNull();
        await Assert.That(s!.Username).IsEqualTo("ona");
        await Assert.That(s.Status).IsEqualTo("loggedIn");
        await Assert.That(s.AuthenticationRequired).IsTrue();
        await Assert.That(s.ShouldShowLoginWarning).IsFalse();
    }

    [Test]
    public async Task AuthDisabled_Hides_Banner_Even_If_NotLoggedIn()
    {
        // Open homelab / dev server: authenticationRequired=false.
        // The banner stays hidden because there's no login to opt
        // into; warning the helm "not logged in" on a server that
        // doesn't HAVE auth would be a false alarm.
        string body = """
        {"status":"notLoggedIn","readOnlyAccess":false,"authenticationRequired":false}
        """;
        var s = await Api(body).GetLoginStatusAsync();

        await Assert.That(s).IsNotNull();
        await Assert.That(s!.AuthenticationRequired).IsFalse();
        await Assert.That(s.ShouldShowLoginWarning).IsFalse();
    }

    [Test]
    public async Task EndpointMissing_404_Returns_Null()
    {
        // Third-party SK server that doesn't ship /skServer/loginStatus
        // returns 404. The chip stays hidden - "we can't tell" is
        // the honest UX. Pinning here so a future change to
        // ResourceHttp's error handling can't accidentally start
        // throwing on 404 (which would crash the page).
        var s = await Api("", HttpStatusCode.NotFound).GetLoginStatusAsync();
        await Assert.That(s).IsNull();
    }

    [Test]
    public async Task TransportFailure_Returns_Null()
    {
        // DNS fail / network drop. Same null-degradation as 404.
        var s = await Api(_ => throw new HttpRequestException("dns fail")).GetLoginStatusAsync();
        await Assert.That(s).IsNull();
    }

    [Test]
    public async Task ExternalCancellation_Returns_Null_NotThrows()
    {
        // The login poll passes a CT; if the page is torn down
        // mid-probe (helm navigates away), the linked CT cancels and
        // the awaiter sees TaskCanceledException. AuthApi swallows
        // that and returns null rather than propagating - the page-
        // teardown path doesn't want to handle a phantom auth
        // exception. Simulates the same cancellation that the request's
        // own timeout would produce, without sleeping the test.
        var http = new HttpClient(new CancelRespectingHandler());
        var sut = new AuthApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<AuthApi>.Instance);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var s = await sut.GetLoginStatusAsync(cts.Token);
        await Assert.That(s).IsNull();
    }

    /// <summary>Handler that respects the request CT so a pre-cancelled
    /// token surfaces as TaskCanceledException - the same surface as
    /// AuthApi's internal 8-s timeout firing.</summary>
    private sealed class CancelRespectingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            // Yield once so the CT-cancelled check has a turn even if
            // the caller cancelled before the SendAsync call landed.
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Test]
    public async Task MalformedJson_Returns_Null()
    {
        // Some proxy returned an HTML error page. Don't crash;
        // surface null so the chip stays hidden until the next
        // poll picks up a clean response.
        var s = await Api("<html>error</html>").GetLoginStatusAsync();
        await Assert.That(s).IsNull();
    }

    [Test]
    public async Task UnexpectedStatus_String_StillReadsAsNotLoggedIn()
    {
        // Future SK-server build ships a third status string ("guest",
        // "locked", whatever). Helm-side classifier treats anything
        // that isn't exactly "loggedIn" (case-insensitive) as not
        // logged in - belt-and-braces against a server-side rename
        // that would otherwise default-to-allow.
        string body = """
        {"status":"guest","readOnlyAccess":true,"authenticationRequired":true}
        """;
        var s = await Api(body).GetLoginStatusAsync();
        await Assert.That(s!.ShouldShowLoginWarning).IsTrue();
    }

    [Test]
    public async Task Hits_Correct_Endpoint_Path()
    {
        // The endpoint is server-implementation-specific; pin the
        // path so a future refactor that points it at /signalk/...
        // (and silently breaks against signalk-server) goes red here.
        string? capturedPath = null;
        string body = """{"status":"notLoggedIn","readOnlyAccess":true,"authenticationRequired":true}""";
        var sut = Api(body, onRequest: req => { capturedPath = req.RequestUri?.AbsolutePath; });

        await sut.GetLoginStatusAsync();

        await Assert.That(capturedPath).IsEqualTo("/skServer/loginStatus");
    }

    // The server has no POST: the session cookie would stay, and sign the next
    // request in again.
    [Test]
    [Arguments(HttpStatusCode.OK)]
    [Arguments(HttpStatusCode.InternalServerError)]
    public async Task Logout_Is_Put_To_The_Server_And_Never_Throws(HttpStatusCode answer)
    {
        (HttpMethod Method, string Url, HttpContent? Body) sent = default;
        await Api(req =>
        {
            sent = (req.Method, req.RequestUri!.AbsoluteUri, req.Content);
            return new HttpResponseMessage(answer) { Content = new StringContent("\"Logout OK\"") };
        }).LogoutAsync();

        await Assert.That(sent).IsEqualTo((HttpMethod.Put, ApiTestHelpers.TestBase + "/signalk/v1/auth/logout", null));
    }

    [Test]
    public async Task A_Request_Without_An_Answer_Is_Given_Up_After_8s()
    {
        var clock = TestClock.New();
        var api = new AuthApi(new HttpClient(new Silent()), ApiTestHelpers.FixedBaseUrl(), clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AuthApi>.Instance);
        var probe = api.GetLoginStatusAsync();

        clock.Advance(TimeSpan.FromSeconds(8) - TimeSpan.FromTicks(1));
        await Assert.That(probe.IsCompleted).IsFalse();
        clock.Advance(TimeSpan.FromTicks(1));

        // Sooner than 8 s of the system's clock.
        await Assert.That(await probe.WaitAsync(TimeSpan.FromSeconds(5))).IsNull();
    }

    private sealed class Silent : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Test]
    public async Task Logout_Without_A_Link_Does_Not_Throw()
    {
        await Api(_ => throw new HttpRequestException("no link")).LogoutAsync();
    }

    private static AuthApi Api(Func<HttpRequestMessage, HttpResponseMessage> answer) => new(
        ApiTestHelpers.MockClient(answer), ApiTestHelpers.FixedBaseUrl(), TimeProvider.System,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<AuthApi>.Instance);
}
