using OnaPlotter.Services.Api;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Auth;

/// <summary>
/// Orchestrates the standalone-mode login flow on top of
/// <see cref="IAuthApi"/> + <see cref="ITokenStore"/> + the credential
/// settings on <see cref="IServerSettings"/>. Single entry point so
/// the Settings login dialog, the ConnectionBootstrap startup hook, and the
/// renewal all funnel through the same persistence rules.
///
/// <para>What lives here vs. what lives in <see cref="ITokenStore"/>:
/// the token store knows about JWT lifetime + storage; this service
/// knows about <i>credentials</i> (username + password) and the
/// "Remember session" / "Remember password" flags that gate
/// persistence. Splitting the two keeps each concern testable on its
/// own and means a future change to "what counts as a credential"
/// (PIN, certificate, etc.) lands here without touching the JWT
/// store.</para>
///
/// <para>Token and password are stored with the server they were given to,
/// and read back for that server only.</para>
///
/// <para>With a stored password the login is renewed in the background shortly
/// before it ends, and again until it works: the server closes the stream of
/// one that has ended. Nothing waits for it. A login the server refused before
/// its time is not renewed, nor is one the helm ended.</para>
/// </summary>
public sealed class AuthSession : OnaPlotter.Services.Startup.IAutoLogin, IDisposable
{
    /// <summary>How long before its end a login is renewed; one with less than
    /// twice that left at half of it.</summary>
    private static readonly TimeSpan RenewalLead = TimeSpan.FromMinutes(5);

    private const double FirstRetryMs = 5_000;
    private const double MaxRetryMs = 60_000;

    // A timer takes some weeks at most: a longer wait is made of several.
    private static readonly TimeSpan MaxTimerWait = TimeSpan.FromDays(1);

    /// <summary>When a token without a lifetime expires.</summary>
    private static readonly DateTime NoExpiry = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);

    /// <summary>The renewal of one login, planned or under way. Cancelled when
    /// another login or a logout takes its place.</summary>
    private sealed class Renewal(DateTime dueUtc) : CancellationTokenSource
    {
        public DateTime DueUtc { get; set; } = dueUtc;
        public int Attempts { get; set; }
        public bool IsRunning { get; set; }
    }

    private readonly IAuthApi _api;
    private readonly ITokenStore _tokens;
    private readonly IServerSettings _settings;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly TimeProvider _time;
    private readonly ISignalkClient _signalk;
    private readonly ILogger<AuthSession> _logger;
    private readonly ITimer _renewalTimer;
    private Renewal? _renewal;

    public AuthSession(IAuthApi api, ITokenStore tokens, IServerSettings settings,
        ISignalKBaseUrl baseUrl, ISignalkClient signalk, TimeProvider time, ILogger<AuthSession> logger)
    {
        _api = api;
        _tokens = tokens;
        _settings = settings;
        _baseUrl = baseUrl;
        _signalk = signalk;
        _time = time;
        _logger = logger;
        _renewalTimer = time.CreateTimer(_ => RenewWhenDue(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _tokens.OnTokenChanged += PlanRenewal;
        // The timer stands still while the device sleeps; the connection
        // changes when it wakes.
        _signalk.OnConnectionChanged += RenewWhenDue;
    }

    public void Dispose()
    {
        _signalk.OnConnectionChanged -= RenewWhenDue;
        _tokens.OnTokenChanged -= PlanRenewal;
        ReplaceRenewal(null);
        _renewalTimer.Dispose();
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>Prompted by ConnectionBootstrap after the settings
    /// have been loaded. Three branches:</summary>
    /// <list type="bullet">
    ///   <item>Token already valid: keep it, return true.</item>
    ///   <item>No valid token but we have this server's creds stored AND
    ///   "Remember password" is on: silently re-login, and try again in the
    ///   background if that fails.</item>
    ///   <item>No valid token and no creds (or password persistence
    ///   off): return false. The Settings login dialog or the helm's
    ///   manual sign-in flow takes over.</item>
    /// </list>
    /// <returns>True when a usable token is in <see cref="ITokenStore"/>
    /// after this call.</returns>
    public async Task<bool> TryAutoLoginAsync(CancellationToken ct = default)
    {
        await _tokens.LoadAsync(ct);
        if (_tokens.IsValid) return true;

        var renewal = new Renewal(UtcNow);
        ReplaceRenewal(renewal);
        return await RenewAsync(renewal).WaitAsync(ct);
    }

    /// <summary>Plans the renewal of the login the store holds now.</summary>
    private void PlanRenewal()
    {
        if (_tokens.ExpiresAtUtc is { } expires)
        {
            var left = expires - UtcNow;
            var lead = left < RenewalLead * 2 ? left / 2 : RenewalLead;
            ReplaceRenewal(expires == NoExpiry ? null : new Renewal(expires - lead));
        }
        // The server refused a login that had time left. One that had not was
        // about to be renewed anyway.
        else if (_renewal is { Attempts: 0 } planned && planned.DueUtc > UtcNow)
        {
            ReplaceRenewal(null);
        }
        RenewWhenDue();
    }

    private void ReplaceRenewal(Renewal? next)
    {
        var last = _renewal;
        _renewal = next;
        // Not only ignored: the answer to a login under way would also set the
        // server's session cookie.
        last?.Cancel();
        last?.Dispose();
    }

    private void RenewWhenDue()
    {
        if (_renewal is not { IsRunning: false } renewal) return;
        var wait = renewal.DueUtc - UtcNow;
        if (wait <= TimeSpan.Zero) _ = RenewAsync(renewal);
        else _renewalTimer.Change(wait < MaxTimerWait ? wait : MaxTimerWait, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Signs in again with the stored password. A failure plans the
    /// next attempt. Never throws.</summary>
    private async Task<bool> RenewAsync(Renewal renewal)
    {
        var server = _baseUrl.BaseUrl;
        var username = _settings.StoredUsername;
        var password = _settings.RememberPassword ? _settings.StoredPasswordFor(server) : "";
        if (string.IsNullOrEmpty(username) || password.Length == 0)
        {
            ReplaceRenewal(null);
            return false;
        }

        renewal.Attempts++;
        renewal.IsRunning = true;
        bool renewed = false;
        try
        {
            renewed = await ObtainTokenAsync(server, username, password, renewal.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[auth] login renewal failed: {Message}", ex.Message);
        }
        renewal.IsRunning = false;

        // A new login, this one's included, or a logout took its place.
        if (_renewal != renewal) return renewed;
        renewal.DueUtc = UtcNow + TimeSpan.FromMilliseconds(Backoff.Delay(FirstRetryMs, renewal.Attempts, MaxRetryMs));
        RenewWhenDue();
        return renewed;
    }

    /// <summary>Helm-driven login from the Settings dialog. Always
    /// updates <see cref="IServerSettings.StoredUsername"/> so the
    /// field round-trips on the next visit. Password persistence
    /// honours <paramref name="rememberPassword"/> (matches the
    /// "Remember password" checkbox in the dialog). Returns true on
    /// 200 from the SK login endpoint, false otherwise, also when the
    /// server was changed before it answered.</summary>
    public async Task<bool> LoginAsync(string username, string password,
        bool rememberPassword, CancellationToken ct = default)
    {
        var server = _baseUrl.BaseUrl;
        if (!await ObtainTokenAsync(server, username, password, ct)) return false;

        await _settings.SetStoredUsernameAsync(username);
        if (rememberPassword)
        {
            await _settings.SetRememberPasswordAsync(true);
            await _settings.SetStoredPasswordAsync(server, password);
        }
        else
        {
            // Make sure a previous "Remember password ON" doesn't
            // leave a stale value behind when the helm signs in
            // again with the checkbox unchecked.
            await _settings.SetRememberPasswordAsync(false);
        }
        return true;
    }

    /// <summary>Signs in at <paramref name="server"/> and stores the token.
    /// False when it gave none, or when the login is not wanted any more by
    /// the time it answers.</summary>
    private async Task<bool> ObtainTokenAsync(string server, string username, string password, CancellationToken ct)
    {
        var result = await _api.LoginAsync(server, username, password, ct);
        // The helm went on to another server: this login is of no use there,
        // and one made there meanwhile stays.
        if (string.IsNullOrEmpty(result?.Token) || ct.IsCancellationRequested || server != _baseUrl.BaseUrl)
            return false;

        // Without a lifetime the token never expires, signalk-server's default.
        var expiresAt = result.TimeToLive is { } seconds
            ? UtcNow + TimeSpan.FromSeconds(Math.Max(MinJwtTtlSeconds, seconds))
            : NoExpiry;
        await _tokens.SetAsync(server, result.Token, expiresAt, persist: _settings.RememberSession, ct);
        return true;
    }

    /// <summary>Explicit helm-driven logout. Order matters:
    ///   <list type="number">
    ///     <item>End the renewal: one under way would sign in again.</item>
    ///     <item>Clear the token store before the password (so an error
    ///     mid-flow can't leave us with a token + no credentials).</item>
    ///     <item>Wipe the persisted password, whichever server's (the username
    ///     stays - it's not a credential).</item>
    ///     <item>Best-effort PUT to <c>/signalk/v1/auth/logout</c>, which
    ///     takes back the session cookie: it would sign the next request in
    ///     again where the server serves the app. A failure goes to the
    ///     log.</item>
    ///   </list>
    /// </summary>
    public async Task LogoutAsync(CancellationToken ct = default)
    {
        ReplaceRenewal(null);
        await _tokens.ClearAsync(ct);
        await _settings.ClearStoredPasswordAsync();
        await _api.LogoutAsync(ct);
    }

    /// <summary>Floor on the persisted expiry. Guards against a
    /// server that returns 0 / negative timeToLive (one such
    /// signalk-server variant existed). 60 s minimum so a single
    /// in-flight request still uses the fresh token.</summary>
    public const int MinJwtTtlSeconds = 60;
}
