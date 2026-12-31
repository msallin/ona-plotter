using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;

namespace OnaPlotter.Tests;

/// <summary>
/// AuthSession is the orchestration layer between IAuthApi (the wire),
/// ITokenStore (JWT lifecycle), and IServerSettings (credential
/// persistence flags). These tests pin the persistence rules - which
/// settings get written, which don't, and how the auto-login startup
/// path behaves under each combination.
/// </summary>
public class AuthSessionTests
{
    private const string Server = "http://boat.local:3000";
    private const string OtherServer = "http://other.local:3000";

    [Test]
    public async Task LoginAsync_Stores_Token_And_Username_Always()
    {
        var (session, settings, store, api) = Build();
        api.NextLogin = new LoginResult { Token = "jwt", TimeToLive = 3600 };

        var ok = await session.LoginAsync("ona", "pwd", rememberPassword: false);

        await Assert.That(ok).IsTrue();
        await Assert.That(store.Token).IsEqualTo("jwt");
        await Assert.That(store.LastSetServer).IsEqualTo(Server);
        await Assert.That(api.LastServer).IsEqualTo(Server);
        await Assert.That(settings.StoredUsername).IsEqualTo("ona");
        // rememberPassword=false: password NOT persisted, RememberPassword
        // explicitly cleared (so a previous opt-in doesn't leak forward).
        await Assert.That(settings.StoredPassword).IsNull();
        await Assert.That(settings.RememberPassword).IsFalse();
    }

    [Test]
    public async Task LoginAsync_With_RememberPassword_Persists_Both()
    {
        var (session, settings, store, api) = Build();
        api.NextLogin = new LoginResult { Token = "jwt", TimeToLive = 3600 };

        await session.LoginAsync("ona", "pwd", rememberPassword: true);

        await Assert.That(settings.RememberPassword).IsTrue();
        await Assert.That(settings.StoredPassword).IsEqualTo((Server, "pwd"));
    }

    [Test]
    public async Task LoginAsync_Returns_False_When_Server_Rejects()
    {
        var (session, settings, store, api) = Build();
        api.NextLogin = null; // simulate 401 / network failure

        var ok = await session.LoginAsync("ona", "wrong", rememberPassword: true);

        await Assert.That(ok).IsFalse();
        await Assert.That(store.Token).IsNull();
        // Settings UNCHANGED on failure - we don't want a typo-and-fail
        // attempt to persist a bad password.
        await Assert.That(settings.StoredUsername).IsEqualTo("");
        await Assert.That(settings.StoredPassword).IsNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task LoginAsync_Persists_The_Token_Only_With_RememberSession(bool remember)
    {
        var (session, settings, store, api) = Build();
        settings.RememberSession = remember;
        api.NextLogin = new LoginResult { Token = "jwt", TimeToLive = 3600 };

        await session.LoginAsync("ona", "pwd", rememberPassword: false);

        await Assert.That(store.LastSetPersist).IsEqualTo(remember);
    }

    [Test]
    public async Task TryAutoLoginAsync_Returns_True_When_Existing_Token_Valid()
    {
        var (session, settings, store, api) = Build();
        store.SeedToken("existing-jwt", validForHours: 6);

        var ok = await session.TryAutoLoginAsync();

        await Assert.That(ok).IsTrue();
        // Token unchanged - no API call needed.
        await Assert.That(store.Token).IsEqualTo("existing-jwt");
        await Assert.That(api.LoginCallCount).IsEqualTo(0);
    }

    // There's nothing we can do silently.
    [Test]
    [Arguments(false, "ona")]
    [Arguments(true, "ona")]
    [Arguments(true, "")]
    public async Task TryAutoLoginAsync_Returns_False_Without_Both_Credentials(bool rememberPassword, string username)
    {
        var (session, settings, store, api) = Build();
        settings.RememberPassword = rememberPassword;
        settings.StoredUsername = username;
        // One of the three is missing: the wish, the name or the password.
        if (!rememberPassword || username.Length == 0) settings.StoredPassword = (Server, "pwd");

        var ok = await session.TryAutoLoginAsync();

        await Assert.That(ok).IsFalse();
        await Assert.That(api.LoginCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task WithoutCredentialsAtStart_NothingSignsInByItselfLater()
    {
        var boat = new Boat();
        boat.Settings.StoredUsername = "ona";
        boat.Settings.RememberPassword = true;
        await boat.Session.TryAutoLoginAsync();

        boat.Settings.StoredPassword = (Server, "pwd");
        boat.Signalk.Connect();

        await Assert.That(boat.Api.LoginCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task TryAutoLoginAsync_Reissues_Token_When_Password_Stored()
    {
        var (session, settings, store, api) = Build();
        settings.RememberPassword = true;
        settings.StoredUsername = "ona";
        settings.StoredPassword = (Server, "pwd");
        api.NextLogin = new LoginResult { Token = "jwt-fresh", TimeToLive = 3600 };

        var ok = await session.TryAutoLoginAsync();

        await Assert.That(ok).IsTrue();
        await Assert.That(store.Token).IsEqualTo("jwt-fresh");
        await Assert.That(api.LoginCallCount).IsEqualTo(1);
        await Assert.That(api.LastServer).IsEqualTo(Server);
        await Assert.That(api.LastUsername).IsEqualTo("ona");
        await Assert.That(api.LastPassword).IsEqualTo("pwd");
    }

    // The server was changed while the app was closed, or in another tab.
    [Test]
    public async Task TryAutoLoginAsync_Keeps_The_Password_From_Another_Server()
    {
        var (session, settings, _, api) = Build();
        settings.RememberPassword = true;
        settings.StoredUsername = "ona";
        settings.StoredPassword = (OtherServer, "pwd");
        api.NextLogin = new LoginResult { Token = "jwt", TimeToLive = 3600 };

        await Assert.That(await session.TryAutoLoginAsync()).IsFalse();
        await Assert.That(api.LoginCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task An_Answer_After_A_Change_Of_Server_Leaves_The_New_Ones_Login_Alone()
    {
        var baseUrl = new FakeBaseUrl(Server);
        var (session, settings, store, api) = Build(baseUrl);
        api.LoginGate = new TaskCompletionSource<LoginResult?>();
        var late = session.LoginAsync("ona", "pwd", rememberPassword: true);

        baseUrl.BaseUrl = OtherServer;
        store.SeedToken("others-jwt", validForHours: 1);
        api.LoginGate.SetResult(new LoginResult { Token = "late-jwt", TimeToLive = 3600 });

        await Assert.That(await late).IsFalse();
        await Assert.That(store.Token).IsEqualTo("others-jwt");
        await Assert.That(settings.StoredPassword).IsNull();
        await Assert.That(settings.StoredUsername).IsEqualTo("");
    }

    [Test]
    public async Task LogoutAsync_Clears_Token_And_Password_But_Not_Username()
    {
        var (session, settings, store, api) = Build();
        store.SeedToken("jwt", validForHours: 1);
        settings.StoredUsername = "ona";
        settings.RememberPassword = true;
        settings.StoredPassword = (Server, "pwd");

        await session.LogoutAsync();

        await Assert.That(store.Token).IsNull();
        await Assert.That(settings.StoredPassword).IsNull();
        // Username stays - it's not a credential. Helm doesn't have to
        // re-type it on next sign-in.
        await Assert.That(settings.StoredUsername).IsEqualTo("ona");
        // The server was told as well.
        await Assert.That(api.LogoutCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task LoginAsync_Floors_Tiny_TimeToLive()
    {
        // Some signalk-server variants return 0 / negative TTL on a
        // misconfigured token. AuthSession floors at 60 s so the
        // freshly-issued token can at least cover one in-flight
        // request rather than landing already-expired.
        var (session, settings, store, api) = Build();
        api.NextLogin = new LoginResult { Token = "jwt-tiny", TimeToLive = 0 };

        await session.LoginAsync("ona", "pwd", rememberPassword: false);

        await Assert.That(store.Token).IsEqualTo("jwt-tiny");
        await Assert.That(store.IsValid).IsTrue();
    }

    private static (AuthSession session, FakeSettings settings, RecordingTokenStore store, FakeAuthApi api) Build(
        FakeBaseUrl? baseUrl = null)
    {
        var settings = new FakeSettings();
        var time = new FakeTimeProvider(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var store = new RecordingTokenStore(time);
        var api = new FakeAuthApi();
        var session = new AuthSession(api, store, settings, baseUrl ?? new FakeBaseUrl(Server), new FakeSignalkClient(), time, NullLogger<AuthSession>.Instance);
        return (session, settings, store, api);
    }

    // signalk-server's default: "timeToLive": null.
    [Test]
    public async Task A_Login_Without_A_Lifetime_Never_Ends()
    {
        var boat = new Boat();
        boat.Api.NextLogin = new LoginResult { Token = "jwt" };
        await boat.Session.LoginAsync("ona", "pwd", rememberPassword: true);

        boat.Time.Advance(TimeSpan.FromHours(48));
        await Assert.That(boat.Tokens.IsValid).IsTrue();

        var reloaded = new Boat(boat);
        await Assert.That(await reloaded.Session.TryAutoLoginAsync()).IsTrue();
        await Assert.That(reloaded.Tokens.Token).IsEqualTo("jwt");
        reloaded.Time.Advance(TimeSpan.FromDays(400));
        await Assert.That(reloaded.Tokens.IsValid).IsTrue();
        await Assert.That(boat.Api.LoginCallCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(60 * 24 * 60, 60 * 24 * 60 - 5)] // longer than one timer takes
    [Arguments(60, 55)]
    [Arguments(4, 2)]
    public async Task A_Login_Is_Renewed_Shortly_Before_It_Ends(int lifetimeMin, int renewedAfterMin)
    {
        var boat = await Boat.SignedInAsync(TimeSpan.FromMinutes(lifetimeMin));
        int changes = 0;
        boat.Tokens.OnTokenChanged += () => changes++;
        boat.Api.NextLogin = new LoginResult { Token = "jwt-2" };

        boat.Time.Advance(TimeSpan.FromMinutes(renewedAfterMin) - TimeSpan.FromSeconds(1));
        await Assert.That(boat.Tokens.Token).IsEqualTo("jwt-1");

        boat.Time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(boat.Tokens.Token).IsEqualTo("jwt-2");
        await Assert.That(changes).IsEqualTo(1);
        await Assert.That((boat.Api.LastServer, boat.Api.LastUsername, boat.Api.LastPassword)).IsEqualTo((Server, "ona", "pwd"));
        boat.Time.Advance(TimeSpan.FromDays(1));
        await Assert.That(boat.Api.LoginCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task A_Renewed_Login_Is_Renewed_In_Its_Turn_And_A_Loaded_One_Too()
    {
        var boat = await Boat.SignedInAsync(TimeSpan.FromHours(1));
        boat.Session.Dispose();
        var reloaded = new Boat(boat);
        reloaded.Api.NextLogin = new LoginResult { Token = "jwt-2", TimeToLive = 3600 };
        await reloaded.Session.TryAutoLoginAsync();

        reloaded.Time.Advance(TimeSpan.FromMinutes(55));
        await Assert.That(reloaded.Tokens.Token).IsEqualTo("jwt-2");
        reloaded.Api.NextLogin = new LoginResult { Token = "jwt-3", TimeToLive = 3600 };
        reloaded.Time.Advance(TimeSpan.FromMinutes(55));

        await Assert.That(reloaded.Tokens.Token).IsEqualTo("jwt-3");
    }

    [Test]
    public async Task Without_A_Stored_Password_The_Login_Ends()
    {
        var boat = await Boat.SignedInAsync(TimeSpan.FromHours(1), rememberPassword: false);

        boat.Time.Advance(TimeSpan.FromHours(2));

        await Assert.That(boat.Tokens.IsValid).IsFalse();
        await Assert.That(boat.Api.LoginCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task A_Failed_Renewal_Tries_Again_Less_And_Less_Often()
    {
        var boat = await Boat.SignedInAsync(TimeSpan.FromHours(1));
        boat.Api.NextLogin = null;
        boat.Time.Advance(TimeSpan.FromMinutes(55));
        await Assert.That(boat.Api.LoginCallCount).IsEqualTo(2);

        foreach (int waitSec in new[] { 5, 10, 20, 40, 60, 60 })
        {
            int before = boat.Api.LoginCallCount;
            boat.Time.Advance(TimeSpan.FromSeconds(waitSec - 1));
            await Assert.That(boat.Api.LoginCallCount).IsEqualTo(before);
            boat.Time.Advance(TimeSpan.FromSeconds(1));
            await Assert.That(boat.Api.LoginCallCount).IsEqualTo(before + 1);
        }

        boat.Api.NextLogin = new LoginResult { Token = "jwt-2" };
        boat.Time.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(boat.Tokens.Token).IsEqualTo("jwt-2");
    }

    [Test]
    public async Task A_Renewal_That_Throws_Tries_Again()
    {
        var boat = await Boat.SignedInAsync(TimeSpan.FromHours(1));
        boat.Api.LoginGate = new TaskCompletionSource<LoginResult?>();
        boat.Api.LoginGate.SetException(new InvalidOperationException("no idea"));
        boat.Time.Advance(TimeSpan.FromMinutes(55));

        boat.Api.LoginGate = null;
        boat.Api.NextLogin = new LoginResult { Token = "jwt-2" };
        boat.Time.Advance(TimeSpan.FromSeconds(5));

        await Assert.That(boat.Tokens.Token).IsEqualTo("jwt-2");
    }

    // The app was started before the server.
    [Test]
    public async Task An_Auto_Login_Without_An_Answer_Is_Tried_Again()
    {
        var boat = await Boat.SignedInAsync(TimeSpan.FromHours(1));
        boat.Session.Dispose();
        boat.Time.Advance(TimeSpan.FromHours(2));
        var reloaded = new Boat(boat);
        await Assert.That(await reloaded.Session.TryAutoLoginAsync()).IsFalse();

        reloaded.Api.NextLogin = new LoginResult { Token = "jwt-2" };
        reloaded.Time.Advance(TimeSpan.FromSeconds(5));

        await Assert.That(reloaded.Tokens.Token).IsEqualTo("jwt-2");
    }

    // Timers stand still while a tablet sleeps, so the login is long over when
    // it wakes: the first request goes out without it, and its 401 clears it.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Login_That_Ended_While_The_Device_Slept_Is_Renewed_Once(bool clearedFirst)
    {
        var time = new SleepyTime();
        var boat = await Boat.SignedInAsync(TimeSpan.FromHours(1), time: time);
        boat.Api.LoginGate = new TaskCompletionSource<LoginResult?>();
        time.Sleep(TimeSpan.FromHours(8));

        if (clearedFirst) await boat.Tokens.ClearAsync();
        boat.Signalk.Disconnect();
        boat.Signalk.Connect();
        boat.Api.LoginGate.SetResult(new LoginResult { Token = "jwt-2" });

        await Assert.That(boat.Tokens.Token).IsEqualTo("jwt-2");
        await Assert.That(boat.Api.LoginCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task A_Login_Refused_Just_As_Its_Renewal_Is_Due_Is_Renewed()
    {
        var time = new SleepyTime();
        var boat = await Boat.SignedInAsync(TimeSpan.FromHours(1), time: time);
        boat.Api.NextLogin = new LoginResult { Token = "jwt-2" };
        time.Sleep(TimeSpan.FromMinutes(55));

        await boat.Tokens.ClearAsync();

        await Assert.That(boat.Tokens.Token).IsEqualTo("jwt-2");
    }

    [Test]
    public async Task An_Auto_Login_That_Throws_Says_It_Failed()
    {
        var boat = await Boat.SignedInAsync(TimeSpan.FromHours(1));
        boat.Session.Dispose();
        boat.Time.Advance(TimeSpan.FromHours(2));
        var reloaded = new Boat(boat);
        var gate = reloaded.Api.LoginGate = new TaskCompletionSource<LoginResult?>();
        gate.SetException(new InvalidOperationException("broken"));

        await Assert.That(await reloaded.Session.TryAutoLoginAsync()).IsFalse();
    }

    [Test]
    public async Task A_Logout_During_A_Renewal_Stays_A_Logout()
    {
        var boat = await Boat.SignedInAsync(TimeSpan.FromHours(1));
        boat.Api.LoginGate = new TaskCompletionSource<LoginResult?>();
        boat.Time.Advance(TimeSpan.FromMinutes(55));

        await boat.Session.LogoutAsync();
        await Assert.That(boat.Api.LastLoginToken.IsCancellationRequested).IsTrue();
        boat.Api.LoginGate.SetResult(new LoginResult { Token = "jwt-2" });
        boat.Time.Advance(TimeSpan.FromHours(1));

        await Assert.That(boat.Tokens.Token).IsNull();
        await Assert.That(boat.Settings.StoredPassword).IsNull();
        await Assert.That(boat.Api.LoginCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task A_Login_The_Server_Refused_Is_Not_Renewed()
    {
        var boat = await Boat.SignedInAsync(TimeSpan.FromHours(1));

        await boat.Tokens.ClearAsync();
        boat.Signalk.Connect();
        boat.Time.Advance(TimeSpan.FromHours(2));

        await Assert.That(boat.Api.LoginCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task The_Helms_Own_Login_Takes_The_Place_Of_A_Renewal_Under_Way()
    {
        var boat = await Boat.SignedInAsync(TimeSpan.FromHours(1));
        var renewal = boat.Api.LoginGate = new TaskCompletionSource<LoginResult?>();
        boat.Time.Advance(TimeSpan.FromMinutes(55));

        boat.Api.LoginGate = null;
        boat.Api.NextLogin = new LoginResult { Token = "jwt-other-user" };
        await boat.Session.LoginAsync("mate", "pwd2", rememberPassword: true);
        renewal.SetResult(new LoginResult { Token = "jwt-2" });

        await Assert.That(boat.Tokens.Token).IsEqualTo("jwt-other-user");
        await Assert.That(boat.Settings.StoredUsername).IsEqualTo("mate");
    }

    [Test]
    public async Task After_Its_End_The_Session_Renews_Nothing()
    {
        var boat = await Boat.SignedInAsync(TimeSpan.FromHours(1));

        boat.Session.Dispose();
        boat.Time.Advance(TimeSpan.FromHours(2));

        await Assert.That(boat.Signalk.HasConnectionListeners).IsFalse();
        await Assert.That(boat.Api.LoginCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Its_End_Takes_Back_A_Renewal_Under_Way()
    {
        var boat = await Boat.SignedInAsync(TimeSpan.FromHours(1));
        boat.Api.LoginGate = new TaskCompletionSource<LoginResult?>();
        boat.Time.Advance(TimeSpan.FromMinutes(55));

        boat.Session.Dispose();

        await Assert.That(boat.Api.LastLoginToken.IsCancellationRequested).IsTrue();
    }

    /// <summary>A session on the real token store. One made from another is the
    /// app after a reload.</summary>
    private sealed class Boat
    {
        private readonly InMemoryKv _storage;
        public FakeSettings Settings { get; }
        public FakeTimeProvider Time { get; }
        public FakeSignalkClient Signalk { get; } = new();
        public FakeAuthApi Api { get; } = new();
        public TokenStore Tokens { get; }
        public AuthSession Session { get; }

        public Boat(Boat? before = null, FakeTimeProvider? time = null)
        {
            _storage = before?._storage ?? new InMemoryKv();
            Settings = before?.Settings ?? new FakeSettings { RememberSession = true };
            Time = before?.Time ?? time ?? TestClock.New();
            var server = new FakeBaseUrl(Server);
            Tokens = new TokenStore(_storage, server, Time);
            Session = new AuthSession(Api, Tokens, Settings, server, Signalk, Time, NullLogger<AuthSession>.Instance);
        }

        public static async Task<Boat> SignedInAsync(TimeSpan lifetime, bool rememberPassword = true, FakeTimeProvider? time = null)
        {
            var boat = new Boat(time: time);
            boat.Api.NextLogin = new LoginResult { Token = "jwt-1", TimeToLive = (int)lifetime.TotalSeconds };
            await boat.Session.LoginAsync("ona", "pwd", rememberPassword);
            return boat;
        }
    }

    /// <summary>A clock that can go on without its timers.</summary>
    private sealed class SleepyTime() : FakeTimeProvider(TestClock.FixedUtcNow)
    {
        private TimeSpan _slept;
        public void Sleep(TimeSpan span) => _slept += span;
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _slept;
    }

    private sealed class FakeAuthApi : IAuthApi
    {
        public LoginResult? NextLogin { get; set; }
        public TaskCompletionSource<LoginResult?>? LoginGate { get; set; }
        public int LoginCallCount { get; private set; }
        public int LogoutCallCount { get; private set; }
        public string? LastServer { get; private set; }
        public string? LastUsername { get; private set; }
        public string? LastPassword { get; private set; }
        public CancellationToken LastLoginToken { get; private set; }

        public Task<LoginStatus?> GetLoginStatusAsync(CancellationToken ct = default)
            => Task.FromResult<LoginStatus?>(null);

        public Task<LoginResult?> LoginAsync(string server, string username, string password, CancellationToken ct = default)
        {
            LoginCallCount++;
            LastServer = server;
            LastUsername = username;
            LastPassword = password;
            LastLoginToken = ct;
            return LoginGate?.Task ?? Task.FromResult(NextLogin);
        }

        public Task LogoutAsync(CancellationToken ct = default)
        {
            LogoutCallCount++;
            return Task.CompletedTask;
        }
    }

    /// <summary>Test-double for ITokenStore that exposes the
    /// persist flag from the last SetAsync so tests can assert on it.</summary>
    private sealed class RecordingTokenStore : ITokenStore
    {
        private readonly TimeProvider _time;
        public RecordingTokenStore(TimeProvider time) { _time = time; }

        public string? Token { get; private set; }
        public DateTime? ExpiresAtUtc { get; private set; }
        public bool IsValid =>
            !string.IsNullOrEmpty(Token)
            && ExpiresAtUtc is not null
            && ExpiresAtUtc.Value - _time.GetUtcNow().UtcDateTime > TimeSpan.FromSeconds(30);
        public bool LastSetPersist { get; private set; }
        public string? LastSetServer { get; private set; }
        public event Action? OnTokenChanged;

        public void SeedToken(string token, double validForHours)
        {
            Token = token;
            ExpiresAtUtc = _time.GetUtcNow().UtcDateTime.AddHours(validForHours);
        }

        public Task SetAsync(string server, string token, DateTime expiresAtUtc, bool persist, CancellationToken ct = default)
        {
            Token = token;
            ExpiresAtUtc = expiresAtUtc;
            LastSetPersist = persist;
            LastSetServer = server;
            OnTokenChanged?.Invoke();
            return Task.CompletedTask;
        }

        public Task ClearAsync(CancellationToken ct = default)
        {
            bool was = Token is not null;
            Token = null;
            ExpiresAtUtc = null;
            if (was) OnTokenChanged?.Invoke();
            return Task.CompletedTask;
        }

        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
