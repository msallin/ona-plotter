using System.Globalization;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Auth;

/// <summary>
/// Default <see cref="ITokenStore"/>. Login held in memory; optional
/// persistence to <see cref="IKeyValueStore"/> when the helm has "Remember
/// session" enabled.
/// <para>
/// The login is kept with the server that gave it, and <see cref="Token"/>
/// compares that server with the current address at every read. So whoever
/// asks first after a change of address, in whatever order the subscribers of
/// <see cref="ISignalKBaseUrl.OnBaseUrlChanged"/> run, never gets another
/// server's token.
/// </para>
/// </summary>
public sealed class TokenStore : ITokenStore
{
    /// <summary>Skew window: a token expiring within this window is
    /// reported as already-expired by <see cref="IsValid"/>. 30 s
    /// matches .NET's default JWT clock-skew tolerance and absorbs
    /// typical helm-tablet vs. server time drift.</summary>
    private static readonly TimeSpan ExpirySkew = TimeSpan.FromSeconds(30);

    /// <summary>The key of the login (<see cref="Login.Stored"/>).
    /// One value, so that two tabs saving at once cannot pair the token of one
    /// server with the address of the other.</summary>
    private const string KeyLogin = SettingKeys.Login;

    /// <summary>A token, the server that gave it (its
    /// <see cref="ISignalKBaseUrl.BaseUrl"/>) and when it expires.</summary>
    private sealed record Login(string Server, DateTime ExpiresAtUtc, string Token)
    {
        /// <summary>The stored text. The expiry is round-trip ISO-8601 ("O"),
        /// which keeps the instant exact and UTC.
        /// <code>http://boat.local:3000 2026-01-01T14:00:00.0000000Z eyJhbGci...</code>
        /// </summary>
        public string Stored => $"{Server} {ExpiresAtUtc.ToString("O", CultureInfo.InvariantCulture)} {Token}";

        /// <summary>Reads <see cref="Stored"/>: server, expiry and token, split
        /// at the first two spaces. Null when it is anything else.</summary>
        public static Login? Parse(string? stored) =>
            stored?.Split(' ', 3) is [{ Length: > 0 } server, var expiry, var token]
            && !string.IsNullOrWhiteSpace(token)
            && DateTime.TryParse(expiry, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAtUtc)
                ? new Login(server, expiresAtUtc, token)
                : null;
    }

    private readonly IKeyValueStore _store;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private bool _loaded;
    private Login? _login;
    // The Token that OnTokenChanged was last raised for.
    private string? _announced;

    public TokenStore(IKeyValueStore store, ISignalKBaseUrl baseUrl, TimeProvider time)
    {
        _store = store;
        _baseUrl = baseUrl;
        _time = time;
        _baseUrl.OnBaseUrlChanged += AnnounceIfChanged;
    }

    private Login? Current => _login is { } login && login.Server == _baseUrl.BaseUrl ? login : null;

    public string? Token => Current?.Token;
    public DateTime? ExpiresAtUtc => Current?.ExpiresAtUtc;
    public bool IsValid => Current is { } login && IsFresh(login);

    private bool IsFresh(Login login) => login.ExpiresAtUtc - _time.GetUtcNow().UtcDateTime > ExpirySkew;

    public event Action? OnTokenChanged;

    private void AnnounceIfChanged()
    {
        if (Token == _announced) return;
        _announced = Token;
        OnTokenChanged?.Invoke();
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_loaded) return;
        await _loadLock.WaitAsync(ct);
        try
        {
            if (_loaded) return;
            string? stored;
            try
            {
                stored = await _store.GetAsync(KeyLogin, ct);
            }
            catch
            {
                // Storage unreadable (private browsing, quota): start
                // with an empty store. The helm gets prompted to sign
                // in next time they need an authed call.
                _loaded = true;
                return;
            }
            // A sign-in or sign-out meanwhile is newer than what was read.
            if (_loaded) return;
            _loaded = true;

            var login = Login.Parse(stored);
            // Drop already-expired tokens at load. Otherwise a tab
            // sitting closed past the JWT lifetime would resurrect a
            // token that's guaranteed to 401 on first use.
            if (login is not null && !IsFresh(login)) login = null;
            _login = login;

            if (login is null && stored is not null) await TryRemoveAsync(ct);
            AnnounceIfChanged();
        }
        finally
        {
            _loadLock.Release();
        }
    }

    public async Task SetAsync(string server, string token, DateTime expiresAtUtc, bool persist,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token)) throw new ArgumentException("Token must be non-empty.", nameof(token));
        if (expiresAtUtc.Kind != DateTimeKind.Utc)
            expiresAtUtc = DateTime.SpecifyKind(expiresAtUtc, DateTimeKind.Utc);

        var login = new Login(server, expiresAtUtc, token);
        _login = login;
        _loaded = true;

        // Not to be persisted: a previous session may have stored one under
        // "Remember session ON". Wipe it so the in-memory and on-disk views
        // agree.
        await (persist ? TryPersistAsync(login, ct) : TryRemoveAsync(ct));

        AnnounceIfChanged();
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        _login = null;
        _loaded = true;
        await TryRemoveAsync(ct);
        AnnounceIfChanged();
    }

    private async Task TryPersistAsync(Login login, CancellationToken ct)
    {
        try
        {
            await _store.SetAsync(KeyLogin, login.Stored, ct);
        }
        catch
        {
            // Persistence failure (private browsing): the
            // in-memory copy still wins, but the token won't
            // survive a reload. Acceptable degraded mode.
        }
    }

    private async Task TryRemoveAsync(CancellationToken ct)
    {
        try
        {
            await _store.RemoveAsync(KeyLogin, ct);
        }
        catch
        {
            // No-op on storage failure - we're already in the
            // recovery path.
        }
    }
}
