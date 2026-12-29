using System.Net;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services.Auth;

namespace OnaPlotter.Tests;

public class AuthHandlerTests
{
    private const string Server = "http://t.local:3000";

    [Test]
    public async Task Bearer_Header_Attached_When_Token_Valid()
    {
        var (handler, captured) = BuildHandler(
            tokenSetup: (store, time) => store.SetAsync(
                Server, "jwt-good", time.GetUtcNow().UtcDateTime.AddHours(1),
                persist: false));

        using var client = new HttpClient(handler);
        var response = await client.GetAsync("http://t.local:3000/api");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(captured.LastRequest!.Headers.Authorization?.Scheme).IsEqualTo("Bearer");
        await Assert.That(captured.LastRequest!.Headers.Authorization?.Parameter).IsEqualTo("jwt-good");
    }

    [Test]
    public async Task No_Header_When_Store_Empty()
    {
        // Same-origin install relies on browser session cookie - the
        // handler must NOT inject an empty / null Authorization header
        // (the value would be unparseable anyway). signalk-server's
        // cookie auth keeps working untouched.
        var (handler, captured) = BuildHandler(tokenSetup: null);

        using var client = new HttpClient(handler);
        await client.GetAsync("http://t.local:3000/api");

        await Assert.That(captured.LastRequest!.Headers.Authorization).IsNull();
    }

    [Test]
    public async Task No_Header_When_Token_Within_Skew_Window()
    {
        // Token expires inside the 30 s skew window: IsValid returns
        // false, handler skips the attach. Request goes anonymous so
        // the helm sees the right 401 instead of a 401 against a
        // stale token they thought was working.
        var (handler, captured) = BuildHandler(
            tokenSetup: (store, time) => store.SetAsync(
                Server, "jwt-aging", time.GetUtcNow().UtcDateTime.AddSeconds(10),
                persist: false));

        using var client = new HttpClient(handler);
        await client.GetAsync("http://t.local:3000/api");

        await Assert.That(captured.LastRequest!.Headers.Authorization).IsNull();
    }

    [Test]
    public async Task Caller_Authorization_Header_Wins()
    {
        var (handler, captured) = BuildHandler(
            tokenSetup: (store, time) => store.SetAsync(
                Server, "jwt-good", time.GetUtcNow().UtcDateTime.AddHours(1),
                persist: false));

        using var client = new HttpClient(handler);
        var req = new HttpRequestMessage(HttpMethod.Get, "http://t.local:3000/api");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", "abc");
        await client.SendAsync(req);

        await Assert.That(captured.LastRequest!.Headers.Authorization?.Scheme).IsEqualTo("Basic");
        await Assert.That(captured.LastRequest!.Headers.Authorization?.Parameter).IsEqualTo("abc");
    }

    private const string Status = "/skServer/loginStatus";

    // signalk-server answers 401 both for a token it does not take and for a
    // user who lacks the right.
    [Test]
    [Arguments(HttpStatusCode.OK, """{"status":"notLoggedIn"}""")]
    [Arguments(HttpStatusCode.NotFound, "")] // no signalk-server
    public async Task A_401_Clears_A_Token_The_Server_Does_Not_Know(HttpStatusCode status, string body)
    {
        var (client, store, kv, inner) = await SignedInAsync(_ => Answer(status, body));

        var response = await client.GetAsync(Server + "/api");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(store.Token).IsNull();
        await Assert.That(kv.Values).IsEmpty();
        await Assert.That(inner.LastRequest!.RequestUri!.AbsoluteUri).IsEqualTo(Server + Status);
        await Assert.That(inner.LastRequest.Headers.Authorization?.Parameter).IsEqualTo("jwt-good");
    }

    [Test]
    [Arguments(HttpStatusCode.OK, """{"status":"loggedIn","userLevel":"readonly"}""")]
    [Arguments(HttpStatusCode.OK, "<html>")]
    [Arguments(HttpStatusCode.OK, "null")]
    [Arguments(HttpStatusCode.BadGateway, """{"status":"notLoggedIn"}""")]
    [Arguments(HttpStatusCode.TooManyRequests, "")]
    public async Task A_401_Keeps_A_Login_The_Server_Does_Not_Deny(HttpStatusCode status, string body)
    {
        var (client, store, _, _) = await SignedInAsync(_ => Answer(status, body));
        int changes = 0;
        store.OnTokenChanged += () => changes++;

        var response = await client.GetAsync(Server + "/plugins/x");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(store.Token).IsEqualTo("jwt-good");
        await Assert.That(changes).IsEqualTo(0);
    }

    [Test]
    public async Task A_401_Reaches_The_Caller_When_The_Server_Is_Not_There_To_Be_Asked()
    {
        var (client, store, _, _) = await SignedInAsync(_ => throw new HttpRequestException("gone"));

        var response = await client.GetAsync(Server + "/api");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(store.Token).IsEqualTo("jwt-good");
    }

    [Test]
    public async Task A_401_Reaches_The_Caller_Whose_Time_Runs_Out_Over_The_Question()
    {
        using var time = new CancellationTokenSource();
        var (client, store, _, _) = await SignedInAsync(_ =>
        {
            time.Cancel();
            throw new OperationCanceledException(time.Token);
        });

        var response = await client.GetAsync(Server + "/api", time.Token);

        await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo("Permission Denied");
        await Assert.That(store.Token).IsEqualTo("jwt-good");
    }

    [Test]
    public async Task A_Login_Made_While_The_Server_Is_Asked_Stays()
    {
        TokenStore? tokens = null;
        var (client, store, _, _) = await SignedInAsync(_ =>
        {
            tokens!.SetAsync(Server, "jwt-new", TestClock.FixedUtcNow.AddHours(1), persist: false).GetAwaiter().GetResult();
            return Answer(HttpStatusCode.OK, """{"status":"notLoggedIn"}""");
        });
        tokens = store;

        await client.GetAsync(Server + "/api");

        await Assert.That(store.Token).IsEqualTo("jwt-new");
    }

    // A mistyped password.
    [Test]
    public async Task A_Refused_Login_Leaves_The_One_Held_Alone()
    {
        var (client, store, _, inner) = await SignedInAsync(_ => throw new InvalidOperationException("not to be asked"));

        var response = await client.PostAsync(Server + "/signalk/v1/auth/login", content: null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(inner.LastRequest!.Headers.Authorization).IsNull();
        await Assert.That(store.Token).IsEqualTo("jwt-good");
    }

    /// <summary>A client with a login, whose server answers every request 401
    /// but the question for the login status.</summary>
    private static async Task<(HttpClient client, TokenStore store, InMemoryKv kv, CapturingHandler inner)> SignedInAsync(
        Func<HttpRequestMessage, HttpResponseMessage> loginStatus)
    {
        var kv = new InMemoryKv();
        var store = new TokenStore(kv, new FakeBaseUrl(Server), TestClock.New());
        await store.SetAsync(Server, "jwt-good", TestClock.FixedUtcNow.AddHours(1), persist: true);
        var inner = new CapturingHandler(req => req.RequestUri!.AbsolutePath == Status
            ? loginStatus(req)
            : Answer(HttpStatusCode.Unauthorized, "Permission Denied"));
        var client = new HttpClient(new AuthHandler(store, ApiTestHelpers.FixedBaseUrl(Server)) { InnerHandler = inner });
        return (client, store, kv, inner);
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    // A login lands while a request is out, sent without a token (null) or
    // with the one before: its 401 says nothing about the new login.
    [Test]
    [Arguments(null)]
    [Arguments("jwt-old")]
    public async Task A_Late_401_Keeps_A_Login_Made_Meanwhile(string? sentWith)
    {
        var kv = new InMemoryKv();
        var time = new FakeTimeProvider(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var expires = time.GetUtcNow().UtcDateTime.AddHours(1);
        var store = new TokenStore(kv, new FakeBaseUrl(Server), time);
        if (sentWith is not null) await store.SetAsync(Server, sentWith, expires, persist: true);
        var inner = new CapturingHandler(_ =>
        {
            store.SetAsync(Server, "jwt-new", expires, persist: true).GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });

        using var client = new HttpClient(new AuthHandler(store, ApiTestHelpers.FixedBaseUrl(Server)) { InnerHandler = inner });
        await client.GetAsync("http://t.local:3000/api");

        await Assert.That(inner.LastRequest!.Headers.Authorization?.Parameter).IsEqualTo(sentWith);
        await Assert.That(store.Token).IsEqualTo("jwt-new");
        await Assert.That(kv.Values.Values.Single()).EndsWith(" jwt-new");
    }

    // An expired token is not sent, so the 401 is an anonymous request's.
    [Test]
    public async Task A_401_Clears_An_Expired_Token()
    {
        var time = new FakeTimeProvider(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var store = new TokenStore(new InMemoryKv(), new FakeBaseUrl(Server), time);
        await store.SetAsync(Server, "jwt-old", time.GetUtcNow().UtcDateTime.AddHours(1), persist: true);
        time.Advance(TimeSpan.FromHours(2));
        var inner = new CapturingHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        using var client = new HttpClient(new AuthHandler(store, ApiTestHelpers.FixedBaseUrl(Server)) { InnerHandler = inner });
        await client.GetAsync("http://t.local:3000/api");

        await Assert.That(store.Token).IsNull();
    }

    // Place search and marine services share the client.
    [Test]
    [Arguments("https://photon.komoot.io/api/?q=x")]
    [Arguments("https://t.local:3000/api")]
    [Arguments("http://t.local/api")]
    [Arguments("http://t.local.example:3000/api")]
    [Arguments("http://t.local:3000@example.org/api")]
    public async Task Another_Origin_Never_Gets_The_Token_And_Cannot_Log_Out(string url)
    {
        var time = new FakeTimeProvider(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var store = new TokenStore(new InMemoryKv(), new FakeBaseUrl(Server), time);
        await store.SetAsync(Server, "jwt-good", time.GetUtcNow().UtcDateTime.AddHours(1), persist: false);
        var inner = new CapturingHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        using var client = new HttpClient(new AuthHandler(store, ApiTestHelpers.FixedBaseUrl(Server)) { InnerHandler = inner });
        await client.GetAsync(url);

        await Assert.That(inner.LastRequest!.Headers.Authorization).IsNull();
        await Assert.That(store.Token).IsEqualTo("jwt-good");
    }

    [Test]
    public async Task After_A_Change_Of_Server_Neither_The_Old_Nor_The_New_One_Is_Sent_The_Token()
    {
        var time = new FakeTimeProvider(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var server = new FakeBaseUrl(Server);
        var store = new TokenStore(new InMemoryKv(), server, time);
        await store.SetAsync(Server, "jwt-good", time.GetUtcNow().UtcDateTime.AddHours(1), persist: false);
        var inner = new CapturingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(new AuthHandler(store, server) { InnerHandler = inner });
        await client.GetAsync("http://t.local:3000/api");
        await Assert.That(inner.LastRequest!.Headers.Authorization).IsNotNull();

        server.BaseUrl = "http://other.local:3000";
        await client.GetAsync("http://t.local:3000/api");
        await Assert.That(inner.LastRequest!.Headers.Authorization).IsNull();
        await client.GetAsync("http://other.local:3000/api");
        await Assert.That(inner.LastRequest!.Headers.Authorization).IsNull();
    }

    [Test]
    [Arguments("https://boat.example", "https://BOAT.example:443/api")]
    [Arguments("http://boat.example:80", "http://boat.example/api")]
    public async Task The_Server_Is_Known_However_Its_Address_Is_Written(string server, string url)
    {
        var time = new FakeTimeProvider(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var store = new TokenStore(new InMemoryKv(), new FakeBaseUrl(server), time);
        await store.SetAsync(server, "jwt-good", time.GetUtcNow().UtcDateTime.AddHours(1), persist: false);
        var inner = new CapturingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));

        using var client = new HttpClient(new AuthHandler(store, ApiTestHelpers.FixedBaseUrl(server)) { InnerHandler = inner });
        await client.GetAsync(url);

        await Assert.That(inner.LastRequest!.Headers.Authorization?.Parameter).IsEqualTo("jwt-good");
    }

    [Test]
    public async Task Non_401_Response_Leaves_Token_Intact()
    {
        var kv = new InMemoryKv();
        var time = new FakeTimeProvider(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var store = new TokenStore(kv, new FakeBaseUrl(Server), time);
        await store.SetAsync(Server, "jwt-good",
            time.GetUtcNow().UtcDateTime.AddHours(1), persist: false);

        var inner = new CapturingHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var handler = new AuthHandler(store, ApiTestHelpers.FixedBaseUrl(Server)) { InnerHandler = inner };

        using var client = new HttpClient(handler);
        await client.GetAsync("http://t.local:3000/api");

        await Assert.That(store.Token).IsEqualTo("jwt-good");
    }

    private static (AuthHandler handler, CapturingHandler captured) BuildHandler(
        Func<TokenStore, FakeTimeProvider, Task>? tokenSetup)
    {
        var time = new FakeTimeProvider(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var store = new TokenStore(new InMemoryKv(), new FakeBaseUrl(Server), time);
        if (tokenSetup is not null) tokenSetup(store, time).GetAwaiter().GetResult();
        var captured = new CapturingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var handler = new AuthHandler(store, ApiTestHelpers.FixedBaseUrl(Server)) { InnerHandler = captured };
        return (handler, captured);
    }

    private sealed class CapturingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            return Task.FromResult(respond(request));
        }
    }
}
