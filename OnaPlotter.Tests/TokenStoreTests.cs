using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using OnaPlotter.Services;
using OnaPlotter.Services.Auth;

namespace OnaPlotter.Tests;

public class TokenStoreTests
{
    private const string Server = "http://boat.local:3000";
    private const string OtherServer = "http://boat.local:30001";
    private const string LoginKey = SettingKeys.Login;

    private static (TokenStore store, InMemoryKv kv, FakeTimeProvider time) Build(FakeBaseUrl? baseUrl = null)
    {
        var kv = new InMemoryKv();
        var time = new FakeTimeProvider(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        return (new TokenStore(kv, baseUrl ?? new FakeBaseUrl(Server), time), kv, time);
    }

    private static DateTime InHours(FakeTimeProvider time, double hours) => time.GetUtcNow().UtcDateTime.AddHours(hours);

    [Test]
    public async Task IsValid_False_When_Empty()
    {
        var (store, _, _) = Build();
        await Assert.That(store.IsValid).IsFalse();
        await Assert.That(store.Token).IsNull();
    }

    [Test]
    public async Task SetAsync_Persist_False_Does_Not_Write_Storage()
    {
        var (store, kv, time) = Build();
        await store.SetAsync(Server, "jwt-2", time.GetUtcNow().UtcDateTime.AddHours(2), persist: false);

        await Assert.That(kv.Values).IsEmpty();
        // In-memory copy still wins for the duration of the session.
        await Assert.That(store.Token).IsEqualTo("jwt-2");
        await Assert.That(store.IsValid).IsTrue();
    }

    [Test]
    public async Task SetAsync_Persist_False_Wipes_Previous_Persisted_Value()
    {
        // Helm flow: previous session had RememberSession ON → saved
        // a token. New session has RememberSession OFF → SetAsync with
        // persist=false. The earlier persisted bytes must NOT survive
        // (otherwise the next reload resurrects an obsolete token).
        var (store, kv, time) = Build();
        await store.SetAsync(Server, "old-jwt", time.GetUtcNow().UtcDateTime.AddHours(2), persist: true);
        await Assert.That(kv.Values[LoginKey]).EndsWith(" old-jwt");

        await store.SetAsync(Server, "new-jwt", time.GetUtcNow().UtcDateTime.AddHours(2), persist: false);
        await Assert.That(kv.Values).IsEmpty();
    }

    // So that a request in flight does not carry one that dies on arrival.
    [Test]
    [Arguments(30, false)]
    [Arguments(31, true)]
    public async Task A_Token_About_To_Expire_Counts_As_Expired(int secondsLeft, bool isValid)
    {
        var (store, _, time) = Build();
        await store.SetAsync(Server, "jwt-3", time.GetUtcNow().UtcDateTime.AddSeconds(secondsLeft), persist: false);
        await Assert.That(store.IsValid).IsEqualTo(isValid);
    }

    [Test]
    public async Task ClearAsync_Drops_Memory_And_Storage()
    {
        var (store, kv, time) = Build();
        await store.SetAsync(Server, "jwt-4", time.GetUtcNow().UtcDateTime.AddHours(2), persist: true);

        await store.ClearAsync();

        await Assert.That(store.Token).IsNull();
        await Assert.That(store.IsValid).IsFalse();
        await Assert.That(kv.Values).IsEmpty();
    }

    [Test]
    public async Task ClearAsync_Idempotent_When_Empty()
    {
        var (store, _, _) = Build();
        int events = 0;
        store.OnTokenChanged += () => events++;
        await store.ClearAsync();
        // Clearing an already-empty store doesn't fire the change
        // event (no transition). Subscribers who rebind the WS on
        // change otherwise reconnect for nothing.
        await Assert.That(events).IsEqualTo(0);
    }

    // A storage that is slow to answer holds no later caller up.
    [Test]
    public async Task A_Load_After_A_Sign_In_Does_Not_Wait_For_The_Storage()
    {
        var kv = new SlowKv();
        var time = TestClock.New();
        var store = new TokenStore(kv, new FakeBaseUrl(Server), time);
        var first = store.LoadAsync();
        await store.SetAsync(Server, "jwt-new", InHours(time, 1), persist: false);

        var second = store.LoadAsync();

        await Assert.That(second.IsCompletedSuccessfully).IsTrue();
        kv.Read.SetResult(null);
        await first;
    }

    [Test]
    public async Task LoadAsync_Of_An_Empty_Storage_Is_No_Login()
    {
        var (store, _, _) = Build();
        int events = 0;
        store.OnTokenChanged += () => events++;

        await store.LoadAsync();

        await Assert.That((store.Token, store.IsValid, events)).IsEqualTo(((string?)null, false, 0));
    }

    [Test]
    public async Task LoadAsync_Restores_Persisted_Token()
    {
        var (store1, kv, time) = Build();
        var expiry = time.GetUtcNow().UtcDateTime.AddHours(6);
        await store1.SetAsync(Server, "jwt-load", expiry, persist: true);

        // Fresh store, same kv: simulates a tab reload.
        var store2 = new TokenStore(kv, new FakeBaseUrl(Server), time);
        await store2.LoadAsync();

        await Assert.That(store2.Token).IsEqualTo("jwt-load");
        await Assert.That(store2.ExpiresAtUtc).IsEqualTo(expiry);
        await Assert.That(store2.IsValid).IsTrue();
        // And stays for the next reload.
        await Assert.That(kv.Values[LoginKey]).EndsWith(" jwt-load");

        // Once read, the storage is not asked again.
        kv.Values[LoginKey] = $"{Server} {InHours(time, 6):O} jwt-of-another-tab";
        await store2.LoadAsync();
        await Assert.That(store2.Token).IsEqualTo("jwt-load");
    }

    [Test]
    public async Task LoadAsync_Drops_Already_Expired_Token()
    {
        // Persist a token, then advance time past its expiry. Reload
        // path must not resurrect it.
        var kv = new InMemoryKv();
        var time = new FakeTimeProvider(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var store1 = new TokenStore(kv, new FakeBaseUrl(Server), time);
        await store1.SetAsync(Server, "jwt-expired", time.GetUtcNow().UtcDateTime.AddMinutes(5), persist: true);

        time.Advance(TimeSpan.FromMinutes(10));

        var store2 = new TokenStore(kv, new FakeBaseUrl(Server), time);
        await store2.LoadAsync();

        await Assert.That(store2.Token).IsNull();
        await Assert.That(store2.IsValid).IsFalse();
        // Expired bytes wiped from storage too.
        await Assert.That(kv.Values).IsEmpty();
    }

    [Test]
    [Arguments("http://boat.local:3000 not-a-date jwt-x")]
    [Arguments("http://boat.local:3000")]
    [Arguments("")]
    [Arguments("http://boat.local:3000 2099-01-01T00:00:00.0000000Z ")]
    [Arguments(" 2099-01-01T00:00:00.0000000Z jwt-x")]
    public async Task LoadAsync_Drops_What_It_Cannot_Read(string value)
    {
        var (store, kv, _) = Build();
        kv.Values[LoginKey] = value;

        await store.LoadAsync();

        await Assert.That(store.Token).IsNull();
        // Scrubbed, so that it can't keep loading.
        await Assert.That(kv.Values).IsEmpty();
    }

    [Test]
    public async Task OnTokenChanged_Fires_On_New_Value_And_Skips_Same_Value()
    {
        var (store, _, time) = Build();
        int events = 0;
        store.OnTokenChanged += () => events++;
        var expiry = time.GetUtcNow().UtcDateTime.AddHours(2);

        await store.SetAsync(Server, "jwt-A", expiry, persist: false);
        await Assert.That(events).IsEqualTo(1);

        // Same JWT + same expiry: no fan-out so subscribers (WS) don't
        // reconnect for nothing.
        await store.SetAsync(Server, "jwt-A", expiry, persist: false);
        await Assert.That(events).IsEqualTo(1);

        // Different JWT: fan out.
        await store.SetAsync(Server, "jwt-B", expiry, persist: false);
        await Assert.That(events).IsEqualTo(2);
    }

    // Whoever hears of the change first asks at once: the WebSocket client may
    // have subscribed before the store.
    [Test]
    public async Task A_Token_Is_Handed_Out_For_Its_Own_Server_Only()
    {
        var baseUrl = new FakeBaseUrl(Server);
        TokenStore? store = null;
        var seen = new List<string?>();
        baseUrl.OnBaseUrlChanged += () => seen.Add(store!.IsValid || store.ExpiresAtUtc is not null ? "valid" : store.Token);
        (store, _, var time) = Build(baseUrl);
        await store.SetAsync(Server, "jwt", InHours(time, 1), persist: false);
        int events = 0;
        store.OnTokenChanged += () => events++;

        baseUrl.BaseUrl = OtherServer;

        await Assert.That(seen).IsEquivalentTo(new string?[] { null });
        // Settings and the radar overlay follow this event.
        await Assert.That(events).IsEqualTo(1);
        baseUrl.BaseUrl = "http://third.local:3000";
        await Assert.That(events).IsEqualTo(1);
    }

    [Test]
    public async Task LoadAsync_Does_Not_Hand_Out_Another_Servers_Saved_Token()
    {
        var (before, kv, time) = Build();
        await before.SetAsync(Server, "jwt", InHours(time, 6), persist: true);

        var store = new TokenStore(kv, new FakeBaseUrl(OtherServer), time);
        int events = 0;
        store.OnTokenChanged += () => events++;
        await store.LoadAsync();

        await Assert.That(store.IsValid).IsFalse();
        await Assert.That(store.Token).IsNull();
        // No reconnect for a login that is of no use here.
        await Assert.That(events).IsEqualTo(0);
    }

    // As at startup: everyone gets the page's own address until the settings
    // are read, and the saved one after.
    [Test]
    public async Task Loading_The_Settings_Is_No_Change_Of_Server()
    {
        var (before, kv, time) = Build();
        await before.SetAsync(Server, "jwt", InHours(time, 6), persist: true);
        kv.Values[SettingKeys.StandaloneMode] = "true";
        kv.Values[SettingKeys.StandaloneServerUrl] = Server;

        var settings = SettingsServiceFactory.Create(kv);
        var store = new TokenStore(kv, SignalKBaseUrlTests.OnPage("http://static.example/", settings), time);
        await settings.InitializeAsync();
        await store.LoadAsync();

        await Assert.That(store.Token).IsEqualTo("jwt");
    }

    // Private browsing: the login lasts as long as the page.
    [Test]
    public async Task Without_A_Storage_The_Login_Is_Kept_In_Memory()
    {
        var time = TestClock.New();
        var store = new TokenStore(new DeadKv(), new FakeBaseUrl(Server), time);

        await store.LoadAsync();
        await Assert.That(store.Token).IsNull();
        await store.SetAsync(Server, "jwt", InHours(time, 1), persist: true);
        await Assert.That(store.IsValid).IsTrue();
        await store.ClearAsync();
        await Assert.That(store.Token).IsNull();
    }

    [Test]
    public async Task A_Storage_That_Could_Not_Be_Read_Is_Not_Asked_Again()
    {
        var kv = new FailsOnceKv();
        var time = TestClock.New();
        var store = new TokenStore(kv, new FakeBaseUrl(Server), time);
        kv.Values[LoginKey] = $"{Server} {InHours(time, 6):O} jwt-saved";

        await store.LoadAsync();
        await store.LoadAsync();

        await Assert.That(store.Token).IsNull();
    }

    [Test]
    public async Task A_Sign_Out_Holds_Though_The_Saved_Login_Could_Not_Be_Removed()
    {
        var kv = new KeepsKv();
        var time = TestClock.New();
        var store = new TokenStore(kv, new FakeBaseUrl(Server), time);
        kv.Values[LoginKey] = $"{Server} {InHours(time, 6):O} jwt-saved";

        await store.ClearAsync();
        await store.LoadAsync();

        await Assert.That(store.Token).IsNull();
    }

    [Test]
    public async Task A_Login_Made_While_The_Saved_One_Is_Read_Stays()
    {
        var kv = new SlowKv();
        var time = TestClock.New();
        var store = new TokenStore(kv, new FakeBaseUrl(Server), time);
        var first = store.LoadAsync();
        var second = store.LoadAsync();

        await store.SetAsync(Server, "jwt-new", InHours(time, 1), persist: false);
        kv.Read.SetResult($"{Server} {InHours(time, 6):O} jwt-saved");
        await Task.WhenAll(first, second);

        await Assert.That(store.Token).IsEqualTo("jwt-new");
    }

    private sealed class DeadKv : InMemoryKv
    {
        public override Task<string?> GetAsync(string key, CancellationToken ct = default) => throw new JSException("SecurityError");
        public override Task SetAsync(string key, string value, CancellationToken ct = default) => throw new JSException("SecurityError");
        public override Task RemoveAsync(string key, CancellationToken ct = default) => throw new JSException("SecurityError");
    }

    private sealed class FailsOnceKv : InMemoryKv
    {
        private bool _failed;

        public override Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            if (_failed) return base.GetAsync(key, ct);
            _failed = true;
            throw new JSException("SecurityError");
        }
    }

    private sealed class KeepsKv : InMemoryKv
    {
        public override Task RemoveAsync(string key, CancellationToken ct = default) => throw new JSException("QuotaExceededError");
    }

    private sealed class SlowKv : InMemoryKv
    {
        public TaskCompletionSource<string?> Read { get; } = new();
        public override Task<string?> GetAsync(string key, CancellationToken ct = default) => Read.Task;
    }
}
