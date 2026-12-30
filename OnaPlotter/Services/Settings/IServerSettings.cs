namespace OnaPlotter.Services.Settings;

/// <summary>
/// Narrow surface for server-connection consumers. Drives the
/// "Standalone mode" feature: when on, OnaPlotter speaks to the
/// SignalK server via the helm-supplied <see cref="StandaloneServerUrl"/>
/// instead of the same-origin assumption baked into the bundled
/// SignalK webapp deploy. Lets the app run from any browser tab
/// (GitHub Pages, file://, a separate static-host) against a remote
/// SK server when CORS is enabled on that server.
///
/// <para>Narrow slice of <see cref="IAppSettings"/>;
/// <see cref="Api.ISignalKBaseUrl"/> binds against this narrow surface so
/// the URL-resolver doesn't have to know about night-mode or chart
/// filters.</para>
///
/// <para>The login state and its token live in
/// <see cref="Auth.ITokenStore"/>, so that "where do I point at?" stays
/// distinct from "how do I authenticate?".</para>
/// </summary>
public interface IServerSettings
{
    /// <summary>When true, OnaPlotter ignores its compile-time +
    /// page-origin SignalK URL and uses <see cref="StandaloneServerUrl"/>
    /// instead. Default false: an embedded webapp install (the helm-
    /// at-the-helm common case) keeps its auto-detected origin
    /// behaviour. Switching this on without a valid URL falls back to
    /// the auto-detected origin (we don't break the app over an empty
    /// field), but the Settings page surfaces the gap with a hint.</summary>
    bool StandaloneMode { get; }

    /// <summary>Origin (scheme + host + port, no path) of the SignalK
    /// server when <see cref="StandaloneMode"/> is on. Empty string
    /// when unset. Set via the Advanced > Standalone mode card on
    /// the Settings page; persisted in localStorage so a reload
    /// re-uses it. An address that cannot be read as an absolute http(s)
    /// one is stored as empty, which means the detected origin.</summary>
    string StandaloneServerUrl { get; }

    /// <summary>Toggle the standalone-mode flag. Persists + fires
    /// <see cref="IAppSettings.OnSettingsChanged"/> so
    /// <c>SignalKBaseUrl</c> can re-resolve the active origin and
    /// <c>SignalkClient</c> can drop + reopen its WebSocket.</summary>
    Task SetStandaloneModeAsync(bool value);

    /// <summary>Set the standalone server URL, normalised (path, query
    /// and fragment stripped, host lower-cased). Empty string clears
    /// it.</summary>
    Task SetStandaloneServerUrlAsync(string value);

    /// <summary>"Remember me" preference: persist the JWT returned by
    /// <c>/signalk/v1/auth/login</c> so a tab reload reuses it until
    /// expiry. Default true (so the helm doesn't have to re-type their
    /// password every time the tab refreshes). Independent of
    /// <see cref="RememberPassword"/>: a session-only persistence is
    /// already a meaningful "remember me" - the helm only re-types
    /// when the JWT expires (typically days, server-configurable).</summary>
    bool RememberSession { get; }

    /// <summary>OPT-IN: also persist the username + password in
    /// localStorage so the auto-login flow can re-issue a fresh JWT
    /// after one expires WITHOUT prompting the helm. Default false;
    /// the Settings UI surfaces a clear "stored in plain text" warning
    /// before turning this on. Storing the password is a real risk -
    /// any script running on this origin (an XSS, a third-party
    /// dependency) can read the value - so the flag stays off-by-
    /// default and the session-only path is the recommended posture.</summary>
    bool RememberPassword { get; }

    /// <summary>Last-used username from the standalone-mode login
    /// dialog. Persisted unconditionally (it's not a credential on its
    /// own) so the helm doesn't re-type it on every visit; a logout keeps
    /// it.</summary>
    string StoredUsername { get; }

    /// <summary>Helm-supplied password used for the auto-login flow, if it
    /// was stored for <paramref name="server"/> (an
    /// <see cref="Api.ISignalKBaseUrl.BaseUrl"/>): one server's password must
    /// never reach another. Empty string when none is stored for that
    /// server.</summary>
    string StoredPasswordFor(string server);

    Task SetRememberSessionAsync(bool value);
    Task SetRememberPasswordAsync(bool value);
    Task SetStoredUsernameAsync(string value);
    /// <summary>Persist the helm's password for <paramref name="server"/>,
    /// in place of any other server's. The caller checks
    /// <see cref="RememberPassword"/>; the setter writes what it is
    /// given.</summary>
    Task SetStoredPasswordAsync(string server, string password);
    /// <summary>Forget the stored password (explicit logout).</summary>
    Task ClearStoredPasswordAsync();
}
