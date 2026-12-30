using Microsoft.AspNetCore.Components;

namespace OnaPlotter.Services.Api;

/// <summary>
/// Resolves the SignalK server base URL. Used by all API clients so the
/// resolution logic (config override vs. page origin vs. helm-supplied
/// standalone URL) lives in one place.
///
/// <para>The base URL can change at runtime when the helm flips
/// "Standalone mode" or edits the server URL on the Settings page.
/// Subscribers listen to <see cref="OnBaseUrlChanged"/> rather than
/// snapshotting the URL at construction. Most callers don't care -
/// they call <see cref="Combine"/> per request and pick up the new
/// URL automatically. <c>SignalkClient</c> is the exception: its
/// WebSocket is opened with a captured Uri at connect-time, so it
/// listens to the event and forces a reconnect.</para>
/// </summary>
public interface ISignalKBaseUrl
{
    /// <summary>Scheme+host+port of the SignalK server (no trailing slash, no path).</summary>
    string BaseUrl { get; }

    /// <summary>Fires when <see cref="BaseUrl"/> resolves to a different
    /// origin than the previous resolution. Filtered: settings-changed
    /// fan-outs that don't touch the URL (theme, alarms, ...) do NOT
    /// fire this event. SignalkClient subscribes to drive reconnect.</summary>
    event Action? OnBaseUrlChanged;

    /// <summary>WebSocket stream URL derived from <see cref="BaseUrl"/>
    /// (<see cref="SignalKUrls.StreamWs"/>).</summary>
    Uri StreamUri();

    /// <summary>Combines the base URL with a relative SignalK API path.</summary>
    string Combine(string path);
}

public sealed class SignalKBaseUrl : ISignalKBaseUrl
{
    private readonly IAppSettings _settings;
    private readonly string _fallbackUrl;
    private string _currentUrl;

    public event Action? OnBaseUrlChanged;

    public SignalKBaseUrl(IConfiguration configuration, NavigationManager nav, IAppSettings settings)
    {
        // Fallback URL: the original resolution (config override OR
        // page origin via NavigationManager). Cached at construction
        // time because neither input changes after boot.
        string? configured = configuration["SignalK:ServerUrl"];
        string url = string.IsNullOrWhiteSpace(configured) || configured == "auto"
            ? nav.BaseUri
            : configured;
        var uri = new Uri(url);
        _fallbackUrl = $"{uri.Scheme}://{uri.Host}:{uri.Port}";

        _settings = settings;
        _currentUrl = ResolveBaseUrl();
        _settings.OnSettingsChanged += HandleSettingsChanged;
    }

    public string BaseUrl => _currentUrl;

    public Uri StreamUri() => SignalKUrls.StreamWs(BaseUrl);

    public string Combine(string path) => BaseUrl + path;

    /// <summary>Pick the active origin. Standalone mode wins when both
    /// the flag is on AND the URL field is non-empty; otherwise we
    /// fall through to the auto-detected origin so an empty field
    /// can't break the app.</summary>
    private string ResolveBaseUrl() =>
        _settings.StandaloneMode && !string.IsNullOrWhiteSpace(_settings.StandaloneServerUrl)
            ? _settings.StandaloneServerUrl
            : _fallbackUrl;

    /// <summary>Settings-changed fan-out subscriber. Filters to URL-
    /// only changes so a theme flip doesn't churn every API client +
    /// the WebSocket. Race-safe: the diff is single-threaded by the
    /// settings event's invocation list.</summary>
    private void HandleSettingsChanged()
    {
        var resolved = ResolveBaseUrl();
        if (string.Equals(resolved, _currentUrl, StringComparison.Ordinal)) return;
        _currentUrl = resolved;
        OnBaseUrlChanged?.Invoke();
    }
}
