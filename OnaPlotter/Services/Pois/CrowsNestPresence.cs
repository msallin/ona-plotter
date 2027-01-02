using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Startup;

namespace OnaPlotter.Services.Pois;

/// <summary>
/// Whether the server has the signalk-crows-nest plugin. Asked on each new
/// link (and a few times after it, as the WebSocket accepts before the plugins
/// have registered), on a change of the login, when the Layers panel opens and
/// when a list request finds it gone. A read that fails changes nothing: a bad
/// link must not take the section away. Nor does the first "absent" on a new
/// link: after a restart of the server the plugin may not be there yet.
/// </summary>
public sealed class CrowsNestPresence : IDisposable
{
    // Apart, so 5, 15 and 30 s after the link came up.
    private static readonly TimeSpan[] s_retries =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15)];

    private readonly ICrowsNestNotesApi _api;
    private readonly ISignalkClient _client;
    private readonly LoginStatusPoller _login;
    private readonly TimeProvider _time;
    private readonly ILogger<CrowsNestPresence> _logger;
    private CancellationTokenSource? _retryCts;
    private bool _isReading;
    private bool _readAgain;
    // The link just came up: one "absent" is not believed, and another read
    // follows.
    private bool _spareAbsent;
    private bool _isDoubted;
    private bool _isDisposed;

    public CrowsNestPresence(ICrowsNestNotesApi api, ISignalkClient client, LoginStatusPoller login, TimeProvider time,
        ILogger<CrowsNestPresence> logger)
    {
        _api = api;
        _client = client;
        _login = login;
        _time = time;
        _logger = logger;
        client.OnConnectionChanged += HandleConnectionChanged;
        login.OnChanged += Refresh;
        // The link may be up already.
        HandleConnectionChanged();
    }

    public bool IsPresent { get; private set; }

    /// <summary><see cref="IsPresent"/> changed.</summary>
    public event Action? Changed;

    /// <summary>Reads once, in the background; after a read under way once
    /// more.</summary>
    public void Refresh()
    {
        if (_isDisposed) return;
        if (_isReading)
        {
            _readAgain = true;
            return;
        }
        BackgroundKick.Run(ReadAsync, _logger, "Crow's Nest presence");
    }

    private void HandleConnectionChanged()
    {
        _retryCts?.Cancel();
        _retryCts = null;
        if (!_client.IsConnected) return;
        _spareAbsent = IsPresent;
        _isDoubted = false;
        _retryCts = new CancellationTokenSource();
        var token = _retryCts.Token;
        Refresh();
        BackgroundKick.Run(() => RetryAsync(token), _logger, "Crow's Nest presence retries");
    }

    private async Task RetryAsync(CancellationToken ct)
    {
        try
        {
            foreach (var wait in s_retries)
            {
                await Task.Delay(wait, _time, ct);
                // A first read that is still out has settled nothing.
                if (IsPresent && !_spareAbsent && !_isDoubted) return;
                Refresh();
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ReadAsync()
    {
        _isReading = true;
        try
        {
            do
            {
                _readAgain = false;
                var result = await _api.IsPresentAsync();
                if (_isDisposed) return;
                if (!result.Success) continue;
                _isDoubted = _spareAbsent && !result.Value;
                _spareAbsent = false;
                if (_isDoubted || result.Value == IsPresent) continue;
                IsPresent = result.Value;
                Changed?.Invoke();
            }
            while (_readAgain);
        }
        finally { _isReading = false; }
    }

    public void Dispose()
    {
        _isDisposed = true;
        _client.OnConnectionChanged -= HandleConnectionChanged;
        _login.OnChanged -= Refresh;
        _retryCts?.Cancel();
    }
}
