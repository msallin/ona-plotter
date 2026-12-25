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
        // Login itself doesn't go through the handler's auto-attach -
        // the request body carries the credentials. If the caller
        // pre-set an Authorization header (e.g. for a one-off token-
        // exchange flow), we leave it alone.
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

    [Test]
    public async Task Token_Cleared_On_401_Response()
    {
        var kv = new InMemoryKv();
        var time = new FakeTimeProvider(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var store = new TokenStore(kv, new FakeBaseUrl(Server), time);
        await store.SetAsync(Server, "jwt-stale",
            time.GetUtcNow().UtcDateTime.AddHours(1), persist: true);

        var inner = new CapturingHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var handler = new AuthHandler(store, ApiTestHelpers.FixedBaseUrl(Server)) { InnerHandler = inner };

        using var client = new HttpClient(handler);
        var response = await client.GetAsync("http://t.local:3000/api");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        // Server invalidated the session: stale local token wiped so
        // the next request goes anonymous (no doomed retry behind the
        // helm's back).
        await Assert.That(store.Token).IsNull();
        await Assert.That(kv.Values).IsEmpty();
    }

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
