using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Settings;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Tests.Components;

/// <summary>The server's address and the sign-in to it, on the Settings
/// page.</summary>
public sealed class ServerCardTests
{
    private const string Server = "http://boat.local:3000";

    private sealed class Rig : IAuthApi, IDisposable
    {
        private readonly BunitContext _ctx = new();
        public AppSettingsService Settings { get; }
        public ITokenStore Tokens => _ctx.Services.GetRequiredService<ITokenStore>();
        public IRenderedComponent<ServerCard> Card { get; }

        public int Logins { get; private set; }
        public int Logouts { get; private set; }
        /// <summary>The server's answers, when the test says.</summary>
        public TaskCompletionSource<LoginResult?> Login { get; set; } = new();
        public TaskCompletionSource Logout { get; } = new();

        public Rig(InMemoryKv? kv = null)
        {
            var storage = kv ?? new InMemoryKv();
            Settings = SettingsServiceFactory.Create(storage);
            Settings.SetStandaloneModeAsync(true).GetAwaiter().GetResult();
            Settings.SetStandaloneServerUrlAsync(Server).GetAwaiter().GetResult();
            var s = _ctx.Services;
            s.AddLogging();
            s.AddSingleton<TimeProvider>(TestClock.New());
            s.AddSingleton<IKeyValueStore>(storage);
            s.AddSingleton<IAppSettings>(Settings);
            s.AddSingleton<IServerSettings>(Settings);
            s.AddSingleton<ISignalKBaseUrl>(ApiTestHelpers.FixedBaseUrl());
            s.AddSingleton<IToastService>(new FakeToastService());
            s.AddSingleton<IAuthApi>(this);
            s.AddSingleton<ISignalkClient>(new FakeSignalkClient());
            s.AddSingleton<ITokenStore, TokenStore>();
            s.AddSingleton<AuthSession>();
            Card = _ctx.Render<ServerCard>();
        }

        public AngleSharp.Dom.IElement Url => Card.Find("#standaloneUrlInput");
        public AngleSharp.Dom.IElement Username => Card.Find("#standaloneUsernameInput");
        public AngleSharp.Dom.IElement Password => Card.Find("#standalonePasswordInput");
        public AngleSharp.Dom.IElement Button => Card.Find("button.map-btn:not(.setting-more)");
        public AngleSharp.Dom.IElement Box(string label) => Card.FindAll("label.form-check")
            .Single(l => l.TextContent.Contains(label)).QuerySelector("input")!;

        public async Task TypeLogin()
        {
            await Username.InputAsync(new() { Value = "ona" });
            await Password.InputAsync(new() { Value = "pwd" });
        }

        public static Task Press(AngleSharp.Dom.IElement field, string key) =>
            field.KeyDownAsync(new KeyboardEventArgs { Key = key });

        public Task<LoginStatus?> GetLoginStatusAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<LoginResult?> LoginAsync(string server, string username, string password, CancellationToken ct = default)
        {
            Logins++;
            return Login.Task;
        }

        public Task LogoutAsync(CancellationToken ct = default)
        {
            Logouts++;
            return Logout.Task;
        }

        public void Dispose() => _ctx.Dispose();
    }

    /// <summary>Holds what is written to or removed from one key until the
    /// test releases it.</summary>
    private sealed class HeldKv : InMemoryKv
    {
        public string? HeldKey { get; set; }
        public TaskCompletionSource Release { get; } = new();

        public override async Task SetAsync(string key, string value, CancellationToken ct = default)
        {
            if (key == HeldKey) await Release.Task;
            await base.SetAsync(key, value, ct);
        }

        public override async Task RemoveAsync(string key, CancellationToken ct = default)
        {
            if (key == HeldKey) await Release.Task;
            await base.RemoveAsync(key, ct);
        }
    }

    // Each stored change reconnects.
    [Test]
    public async Task TheAddress_IsStoredOnEnter_AndNotAgainUnchanged()
    {
        using var rig = new Rig();
        int changes = 0;
        rig.Settings.OnSettingsChanged += () => changes++;

        await rig.Url.InputAsync(new() { Value = "http://other.local:3000" });
        await Rig.Press(rig.Url, "Tab");
        await Assert.That(changes).IsEqualTo(0);

        await Rig.Press(rig.Url, "Enter");
        await rig.Url.BlurAsync(new());

        await Assert.That(rig.Settings.StandaloneServerUrl).IsEqualTo("http://other.local:3000");
        await Assert.That(changes).IsEqualTo(1);
    }

    // The browser's storage answers later than the key press.
    [Test]
    public async Task TheStoredAddress_IsShown_OnceItIsWritten()
    {
        var storage = new HeldKv();
        using var rig = new Rig(storage);
        storage.HeldKey = SettingKeys.StandaloneServerUrl;

        await rig.Url.InputAsync(new() { Value = "http://other.local:3000/admin" });
        var press = Rig.Press(rig.Url, "Enter");
        storage.Release.SetResult();
        await press;

        await Assert.That(rig.Url.GetAttribute("value")).IsEqualTo("http://other.local:3000");
    }

    [Test]
    public async Task WhileSigningIn_ASecondPressSendsNothing()
    {
        using var rig = new Rig();
        await rig.Username.InputAsync(new() { Value = "ona" });
        await Rig.Press(rig.Username, "Enter");
        await Assert.That(rig.Logins).IsEqualTo(0).Because("there is no password yet");

        await rig.TypeLogin();
        await Rig.Press(rig.Password, "Tab");
        await Assert.That(rig.Logins).IsEqualTo(0);

        var first = rig.Button.ClickAsync(new());
        await Assert.That(rig.Button.TextContent.Trim()).IsEqualTo("Signing in...");
        await Assert.That(rig.Button.HasAttribute("disabled")).IsTrue();
        await rig.Button.ClickAsync(new());

        await Assert.That(rig.Logins).IsEqualTo(1);
        rig.Login.SetResult(new LoginResult { Token = "jwt", TimeToLive = 3600 });
        await first;
        await Assert.That(rig.Card.Markup).Contains("Signed in as");
    }

    // Signed in as soon as the token is there, while the rest is still written.
    [Test]
    public async Task WhileTheSignInIsBeingStored_SignOutWaits()
    {
        var storage = new HeldKv();
        using var rig = new Rig(storage);
        storage.HeldKey = SettingKeys.StandalonePassword;
        rig.Login.SetResult(new LoginResult { Token = "jwt", TimeToLive = 3600 });
        await rig.Box("Remember password").ChangeAsync(new() { Value = true });
        await rig.TypeLogin();

        var signIn = rig.Button.ClickAsync(new());
        rig.Card.WaitForElement("button.map-btn:not(.map-btn-main, .setting-more)");
        await Assert.That(rig.Button.HasAttribute("disabled")).IsTrue();
        await rig.Button.ClickAsync(new());

        await Assert.That(rig.Logouts).IsEqualTo(0);
        storage.Release.SetResult();
        await signIn;
        await Assert.That(rig.Button.HasAttribute("disabled")).IsFalse();
    }

    // The token is gone at once, the storage and the server answer later.
    [Test]
    public async Task WhileSigningOut_TheFormDoesNotClaimToSignIn()
    {
        var storage = new HeldKv();
        using var rig = new Rig(storage);
        rig.Login.SetResult(new LoginResult { Token = "jwt", TimeToLive = 3600 });
        await rig.TypeLogin();
        await rig.Button.ClickAsync(new());
        storage.HeldKey = SettingKeys.Login;

        var signOut = rig.Button.ClickAsync(new());

        await Assert.That(rig.Button.TextContent.Trim()).IsEqualTo("Sign in");
        await Assert.That(rig.Button.HasAttribute("disabled")).IsTrue();
        storage.Release.SetResult();
        rig.Logout.SetResult();
        await signOut;
        await Assert.That(rig.Logouts).IsEqualTo(1);
    }

    [Test]
    public async Task ASignInThatThrows_SaysSo_AndMayBeTriedAgain()
    {
        using var rig = new Rig();
        rig.Login.SetException(new InvalidOperationException("no route to host"));
        await rig.TypeLogin();

        await rig.Button.ClickAsync(new());

        await Assert.That(rig.Card.Find(".alert-warning").TextContent.Trim()).IsEqualTo("Sign-in error: no route to host");
        await Assert.That(rig.Button.HasAttribute("disabled")).IsFalse();
    }

    [Test]
    public async Task TheBoxes_DecideWhatASignInKeeps()
    {
        using var rig = new Rig();
        rig.Login.SetResult(new LoginResult { Token = "jwt", TimeToLive = 3600 });
        await rig.Box("Remember session").ChangeAsync(new() { Value = false });
        await rig.Box("Remember password").ChangeAsync(new() { Value = true });
        await rig.TypeLogin();

        await rig.Button.ClickAsync(new());

        await Assert.That(rig.Settings.RememberSession).IsFalse();
        await Assert.That(rig.Settings.StoredPasswordFor(ApiTestHelpers.FixedBaseUrl().BaseUrl)).IsEqualTo("pwd");
    }
}
